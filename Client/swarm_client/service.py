import asyncio
import contextlib
import json
import os
from pathlib import Path
import secrets
import shutil
import signal
import uuid

import aiohttp

from . import __version__
from .activity import ActivityReporter
from .backend import BackendError, BackendLink
from .claude import Channel, ClaudeAdapter, identity_file
from .codex import CodexAdapter
from .codex_rpc import CodexRpc
from .harness import SPAWN_OPENER, HarnessAdapter, HarnessError, StartedConversationError
from .mcp_setup import SERVER_NAME, T3_SERVER_NAME, TOOLS, registration_command
from .t3 import T3Adapter
from .protocol import MAX_SESSIONS
from .storage import Storage, backend_origin, project_settings, read_json, stable_session_id, write_json
from .workspace_tools import WORKSPACE_OPERATIONS, WORKSPACE_FIELDS

if os.name == "nt":
    import msvcrt
else:
    import fcntl

MAX_LOCAL_REQUEST_BYTES = 128 * 1024
# Agent-to-agent fields a tool call may set. The calling session always comes from the attachment.
AGENT_FIELDS = {
    "agent.list": set(),
    "agent.send": {"targetSessionId", "prompt", "channelId", "parentRequestId", "notify"},
    "agent.result": {"requestId"},
}
# Ask-and-wait question fields. The answer later arrives as a new requestKind "answer" submission.
QUESTION_FIELDS = {"question", "options", "channelId", "replyToMessageId", "requestId"}
T3_SUBAGENT_DEPTH = 4
# Harnesses /spawn can start headless. Claude Code needs an interactive launch for Channels.
SPAWN_HARNESSES = {"t3", "codex"}


class Connector:
    def __init__(self, storage, http):
        self.storage, self.http = storage, http
        self.links = {}
        self.pairings = {}
        self.adapters: dict[object, HarnessAdapter] = {}
        self.t3_parents = {}
        self.liveness_seconds = float(os.environ.get("SWARM_LIVENESS_SECONDS", "30"))
        self.activity = ActivityReporter(self, float(os.environ.get("SWARM_ACTIVITY_SECONDS", "60")))

    async def post(self, origin, path, payload):
        async with self.http.post(origin + path, json=payload, allow_redirects=False) as response:
            if response.status != 200:
                raise BackendError(f"backend_http_{response.status}")
            return await response.json()

    async def dispatch(self, request):
        operation = request["operation"]
        if operation == "status":
            return {"status": "running", "version": __version__, "machine": self.storage.config,
                    "backends": [{"backend": origin, "state": link.state,
                                  "sessions": list(link.sessions.values())}
                                 for origin, link in self.links.items()]}
        if request.get("auto") and operation in {
                "chat", "workspace", "agent", "mcp-status", "claude-poll", "claude-reply", "disconnect"}:
            harness = request.get("harness", "codex")
            native_id = request.get("harness_session_id")
            if not native_id:
                raise BackendError("mcp_thread_identity_missing")
            if harness == "claude":
                try:
                    identity = read_json(identity_file(self.storage.home, request["hook_id"]), {})
                except (KeyError, ValueError):
                    identity = {}
                if identity.get("session_id") != native_id:
                    raise BackendError("claude_live_session_identity_unavailable")
            matches = self.native_matches(harness, native_id)
            via_subagent = None
            if not matches and harness == "t3":
                matches = await self.t3_ancestor_matches(native_id)
                via_subagent = native_id
            if len(matches) != 1:
                raise BackendError("mcp_session_missing_or_ambiguous")
            link, session = matches[0]
            if via_subagent and operation == "disconnect":
                raise BackendError("disconnect_from_subagent_not_allowed")
            if harness == "claude" and identity.get("workspace") != session["workspace"]:
                raise BackendError("claude_workspace_mismatch")
            if harness == "claude":
                # Lets the liveness monitor notice SessionEnd for this exact conversation.
                session["claude_identity"] = str(identity_file(self.storage.home, request["hook_id"]))
                if isinstance(identity.get("model"), str):
                    session["registration"]["model"] = identity["model"][:100]
            if operation in {"claude-poll", "claude-reply"}:
                return await self.claude_channel(link, session, request)
            if operation == "disconnect":
                request = {**request, "backend": link.origin,
                           "session_id": session["registration"]["sessionId"]}
            else:
                result = await self.session_tool(link, {**request, "session_id": session["registration"]["sessionId"]})
                if via_subagent and operation == "mcp-status":
                    result = {**result, "via_subagent_thread": via_subagent}
                elif operation == "mcp-status" and harness in {"claude", "t3"} and link.state == "connected":
                    self.mark_mcp_ready(session)
                return result
        origin = backend_origin(request["backend"])
        if operation == "pair-start":
            if len(self.pairings) >= 50:
                self.pairings.clear()
            challenge = await self.post(origin, "/api/pairing/start", {
                "machineId": self.storage.config["machine_id"],
                "machineName": self.storage.config["machine_name"]})
            self.pairings[origin] = challenge
            return {"status": "pairing_required", "backend": origin,
                    "discord_command": "/swarm-pair pairing-id:" + challenge["pairingId"],
                    "expires_at": challenge["expiresAt"]}
        if operation == "pair-complete":
            challenge = self.pairings.get(origin)
            if challenge is None:
                raise BackendError("pairing_not_started")
            credential = await self.post(origin, "/api/pairing/complete", {
                "pairingId": challenge["pairingId"], "secret": challenge["secret"], "code": request["code"]})
            self.storage.credentials[origin] = credential
            self.storage.save_credentials()
            self.pairings.pop(origin, None)
            old = self.links.pop(origin, None)
            sessions = old.sessions if old else {}
            if old:
                await old.close()
            link = self.get_link(origin)
            link.sessions = sessions
            return {"status": "authenticated", "owner_id": credential["ownerId"]}
        if origin not in self.storage.credentials:
            return {"status": "pairing_required", "backend": origin}
        link = self.get_link(origin)
        if operation == "connect":
            result = await self.connect_session(link, request)
            session = result["session"]
            await self.setup_mcp(link, session)
            return {**result, "status": session["state"], "mcp": session["mcp"]}
        if operation == "disconnect":
            async with link.lock:
                session = await self.drop_session(link, request["session_id"])
                return {"status": "disconnected", "removed": session is not None}
        if operation == "sessions":
            return await link.request("session.list")
        if operation in {"chat", "workspace", "agent", "mcp-status"}:
            return await self.session_tool(link, request)
        raise ValueError("Unknown operation")

    def native_matches(self, harness, native_id):
        return [(link, session) for link in self.links.values() for session in link.sessions.values()
                if session.get("harness_session_id") == native_id and
                session["registration"]["harness"] == harness]

    async def t3_ancestor_matches(self, thread_id):
        """Resolve a T3 subagent thread to the one registered session of its nearest connected ancestor.

        Only the immutable parent links are cached; every step is matched against the live
        registry, so a child never outlives its ancestor's registration.
        """
        adapters = {session["adapter_key"] for link in self.links.values() for session in link.sessions.values()
                    if session["registration"]["harness"] == "t3" and session.get("adapter_key") in self.adapters}
        found = set()
        for key in adapters:
            current = thread_id
            for _ in range(T3_SUBAGENT_DEPTH):
                try:
                    current = await self.t3_parent(key, current)
                except HarnessError:
                    current = None
                if current is None:
                    break
                matches = [(link, session) for link, session in self.native_matches("t3", current)
                           if session.get("adapter_key") == key]
                if matches:
                    found.update((link.origin, session["registration"]["sessionId"]) for link, session in matches)
                    break
        if len(found) > 1:
            raise BackendError("mcp_session_missing_or_ambiguous")
        if not found:
            return []
        origin, session_id = found.pop()
        link = self.links.get(origin)
        session = link.sessions.get(session_id) if link else None
        return [(link, session)] if session else []

    async def t3_parent(self, key, thread_id):
        cache = self.t3_parents.setdefault(key, {})
        if thread_id not in cache:
            data = await self.adapters[key].call("show", "--messages", "0", "--", thread_id)
            thread = data.get("thread") or {}
            if thread.get("threadId") != thread_id:
                raise HarnessError("t3_thread_unavailable")
            parent = thread.get("parentThreadId")
            subagent = thread.get("relationshipToParent") == "subagent"
            if len(cache) >= 512:
                cache.clear()
            cache[thread_id] = parent if subagent and isinstance(parent, str) and parent else None
        return cache[thread_id]

    @staticmethod
    def mark_mcp_ready(session):
        claude = session["registration"]["harness"] == "claude"
        guidance = session.get("mcp", {}) if claude else {}
        tools = TOOLS | {"swarm_channel_reply"} if claude else TOOLS
        server = T3_SERVER_NAME if session["registration"]["harness"] == "t3" else SERVER_NAME
        session["mcp"] = {**guidance, "ready": True, "state": "enabled",
                          "server": server, "tools": sorted(tools)}

    async def claude_channel(self, link, session, request):
        if (session["registration"]["harness"] != "claude" or
                not session.get("control_requested") or session["state"] != "registered"):
            raise BackendError("claude_channel_unavailable")
        adapter = self.adapters["claude"]
        receiver = str(uuid.UUID(request["receiver"]))
        try:
            if request["operation"] == "claude-poll":
                return {"status": "ok", "event": await adapter.poll(session, receiver)}
            output = request["output"]
            if not isinstance(output, str):
                raise BackendError("invalid_claude_reply")
            verified = await adapter.reply(session, receiver, request["request_id"], output)
            if verified:
                async with link.lock:
                    current = link.sessions.get(session["registration"]["sessionId"])
                    if current is not session or not session.get("control_requested"):
                        raise BackendError("claude_channel_unavailable")
                    session["registration"]["control"] = True
                    self.mark_mcp_ready(session)
                    await self.register_when_connected(link, session)
            return {"status": "ok"}
        except HarnessError as error:
            raise BackendError(str(error)) from None

    async def monitor_claude_channels(self):
        while True:
            await asyncio.sleep(2)
            adapter = self.adapters.get("claude")
            if adapter is None:
                continue
            for link in list(self.links.values()):
                for session in list(link.sessions.values()):
                    registration = session["registration"]
                    if registration["harness"] != "claude" or not registration["control"]:
                        continue
                    async with link.lock:
                        session_id = registration["sessionId"]
                        if link.sessions.get(session_id) is not session or not registration["control"]:
                            continue
                        channel = adapter.channels.get(session_id)
                        if adapter.available(channel):
                            continue
                        registration["control"] = False
                        if channel:
                            await adapter.reset(channel)
                        session["mcp"] = {**session.get("mcp", {}),
                                          "ready": False, "state": "channel_unavailable"}
                        await self.register_when_connected(link, session)

    async def setup_mcp(self, link, session):
        harness = session["registration"]["harness"]
        if not session.get("control_requested"):
            session["mcp"] = {"ready": False, "state": "manual_setup"}
            return
        if harness == "codex":
            session["mcp"] = {"ready": False, "state": "pending"}
            for _ in range(50):
                if session["state"] != "pending" or link.state == "pairing_required":
                    break
                await asyncio.sleep(0.1)
            if session["state"] != "registered":
                return
        try:
            async with asyncio.timeout(25):
                adapter = self.adapters[session["adapter_key"]]
                session["mcp"] = await adapter.setup_mcp(self.storage.home, session)
        except (HarnessError, TimeoutError, OSError, ValueError, KeyError, TypeError) as error:
            code = str(error) if isinstance(error, HarnessError) else "mcp_setup_failed"
            session["mcp"] = {"ready": False, "state": "failed", "error": code}
            if harness == "codex" and code != "mcp_config_conflict":
                session["mcp"]["registration_command"] = registration_command(self.storage.home)

    async def session_tool(self, link, request):
        # MCP is bound to one attachment, never an arbitrary session supplied by a tool call.
        session_id = request.get("session_id")
        if session_id:
            session = link.sessions.get(session_id)
        else:
            candidates = [s for s in link.sessions.values()
                          if request.get("harness_session_id") and
                          s.get("harness_session_id") == request["harness_session_id"] and
                          s["workspace"] == request.get("workspace")]
            if len(candidates) != 1:
                raise BackendError("mcp_session_missing_or_ambiguous")
            session = candidates[0]
        if not session or session["state"] != "registered":
            raise BackendError("session_not_registered")
        if request.get("operation") == "mcp-status":
            return {"status": "ok", "backend": link.origin, "connection": link.state,
                    "session": session["registration"], "overlaps": session.get("overlaps", [])}
        kind = request["kind"]
        if kind in WORKSPACE_OPERATIONS:
            fields = WORKSPACE_FIELDS
        elif kind in {"discord.channel", "discord.read", "discord.send"}:
            fields = {"channelId", "content", "replyToMessageId", "limit", "beforeMessageId", "afterMessageId"}
        elif kind == "discord.react":
            fields = {"channelId", "messageId", "emoji"}
        elif kind == "discord.emojis":
            fields = {"channelId", "query", "limit", "afterEmojiId"}
        elif kind in AGENT_FIELDS:
            fields = AGENT_FIELDS[kind]
        elif kind == "question.ask":
            fields = QUESTION_FIELDS
        else:
            raise BackendError("invalid_tool_operation")
        payload = {key: request[key] for key in fields if key in request}
        payload["sessionId"] = session["registration"]["sessionId"]
        try:
            # A send waits for Discord and for the target connector's acknowledgment (12 s) on the backend.
            # A question waits for Discord (owner access check, post) for up to 12 s on the backend.
            timeout = {"agent.send": 30, "question.ask": 20}.get(kind)
            response = await link.request(kind, payload, **({"timeout": timeout} if timeout else {}))
            if kind in AGENT_FIELDS or kind == "question.ask":
                # Agent results carry their own request "status"; keep it apart from the RPC status.
                return {"status": "ok", "result": response["payload"]}
            return {"status": "ok", **response["payload"]}
        except (BackendError, TimeoutError, aiohttp.ClientError, OSError) as error:
            if kind == "agent.send" and (not isinstance(error, BackendError) or str(error) == "connection_lost"):
                raise BackendError("agent_delivery_unknown_check_results") from None
            if kind == "question.ask" and (not isinstance(error, BackendError) or str(error) == "connection_lost"):
                raise BackendError("question_delivery_unknown_check_discord") from None
            if kind == "discord.send" and (not isinstance(error, BackendError) or
                    str(error) in {"connection_lost", "chat_delivery_unknown_check_discord"}):
                raise BackendError("chat_delivery_unknown_check_discord") from None
            if kind in WORKSPACE_OPERATIONS and kind.rsplit(".", 1)[1] in {"create", "update", "delete"}:
                if not isinstance(error, BackendError) or str(error) == "connection_lost":
                    raise BackendError("workspace_delivery_unknown_read_before_retry") from None
            raise

    async def connect_session(self, link, request):
        async with link.lock:
            harness_id = request.get("harness_session_id")
            harness = request["harness"]
            # A conversation's identity, not the connect call, determines its session ID, so a
            # reconnect or a connector restart keeps defaults and history bound to the same row.
            session_id = self.session_id_for(link, harness, harness_id) if harness_id else str(uuid.uuid4())
            existing = link.sessions.get(session_id) if harness_id else None
            control_requested = bool(request.get("control"))
            socket = request.get("codex_socket")
            adapter_key = None
            if control_requested:
                adapter_key = await self.attach_adapter(request)
            if harness in {"claude", "t3"} and harness_id:
                if any(s is not existing and s.get("harness_session_id") == harness_id and
                       s["registration"]["harness"] == harness
                       for backend in self.links.values() for s in backend.sessions.values()):
                    raise BackendError("mcp_session_missing_or_ambiguous")
            if existing is None and len(link.sessions) >= MAX_SESSIONS:
                raise BackendError("session_limit")
            channel = None
            # Channel state contains local callbacks and must stay out of JSON responses.
            if harness == "claude":
                channel = self.adapters["claude"].channels.setdefault(session_id, Channel()) if control_requested else None
                if channel is None and "claude" in self.adapters:
                    removed = self.adapters["claude"].channels.pop(session_id, None)
                    if removed:
                        await ClaudeAdapter.reset(removed)
            control = control_requested and (harness != "claude" or self.adapters["claude"].available(channel))
            model = await self.current_model(adapter_key, request) if control_requested else None
            if existing:
                if existing["workspace"] != request["workspace"] or \
                        existing["registration"]["projectId"] != request["project"]:
                    # Same conversation, new project/workspace: update the one registration in place.
                    existing["workspace"] = request["workspace"]
                    existing["registration"]["projectId"] = request["project"]
                    existing["registration"]["name"] = request["name"]
                if model:
                    existing["registration"]["model"] = model
                if "control" in request:
                    existing["registration"]["control"] = control
                    existing["control_requested"] = control_requested
                    existing["adapter_key"] = adapter_key
                    existing["codex_socket"] = socket if control else None
                if request.get("name_explicit"):
                    existing["registration"]["name"] = request["name"]
                if request.get("mode_explicit"):
                    existing["registration"]["mode"] = request["mode"]
                await self.register_when_connected(link, existing)
                return {"status": existing["state"], "session": existing}
            session = {
                "registration": {
                    "sessionId": session_id, "name": request["name"], "projectId": request["project"],
                    "harness": harness, "mode": request["mode"], "control": control,
                    **({"model": model} if model else {}),
                },
                "workspace": request["workspace"], "harness_session_id": harness_id,
                "codex_socket": socket, "adapter_key": adapter_key, "control_requested": control_requested,
                "state": "pending",
            }
            link.sessions[session_id] = session
            await self.register_when_connected(link, session)
            return {"status": session["state"], "session": session}

    def session_id_for(self, link, harness, native_id):
        owner = self.storage.credentials.get(link.origin, {}).get("ownerId", "")
        return stable_session_id(self.storage.config["machine_id"], owner, link.origin, harness, native_id)

    async def current_model(self, adapter_key, request):
        adapter = self.adapters.get(adapter_key)
        if adapter is None:
            return None
        state = await self.inspect(adapter, {"harness_session_id": request.get("harness_session_id"),
                                             "workspace": request["workspace"],
                                             "registration": {"harness": request["harness"]}})
        return state.get("model")

    @staticmethod
    async def inspect(adapter, session):
        """Best effort: {"alive": True/False/None (unknown), "model": str|None}. Never raises."""
        try:
            async with asyncio.timeout(10):
                state = await adapter.inspect(session)
        except (HarnessError, TimeoutError, OSError, ValueError, KeyError, TypeError, AttributeError):
            return {"alive": None}
        model = state.get("model")
        if not (isinstance(model, str) and 0 < len(model) <= 100 and model.isprintable()):
            state = {**state, "model": None}
        return state

    async def drop_session(self, link, session_id):
        """Remove an ended conversation locally and from the backend (and so from Discord pickers)."""
        session = link.sessions.pop(session_id, None)
        if session is None:
            return None
        if session["registration"]["harness"] == "claude" and "claude" in self.adapters:
            channel = self.adapters["claude"].channels.pop(session_id, None)
            if channel:
                await ClaudeAdapter.reset(channel)
        if link.state == "connected":
            try:
                await link.request("session.unregister", {"sessionId": session_id})
            except (BackendError, TimeoutError, aiohttp.ClientError):
                # Close the transport so the backend cannot keep an orphan registration.
                if link.ws:
                    await link.ws.close()
        return session

    async def check_liveness(self):
        """One pass: unregister conversations that ended, refresh models that changed."""
        for link in list(self.links.values()):
            for session in list(link.sessions.values()):
                adapter = self.adapters.get(session.get("adapter_key"))
                if not session.get("control_requested") or adapter is None:
                    continue  # Registration-only sessions have no harness to ask.
                state = await self.inspect(adapter, session)
                async with link.lock:
                    session_id = session["registration"]["sessionId"]
                    if link.sessions.get(session_id) is not session:
                        continue
                    if state.get("alive") is False:
                        await self.drop_session(link, session_id)
                    elif state.get("model") and state["model"] != session["registration"].get("model"):
                        session["registration"]["model"] = state["model"]
                        await self.register_when_connected(link, session)

    async def monitor_liveness(self):
        while True:
            await asyncio.sleep(self.liveness_seconds)
            await self.check_liveness()

    async def attach_adapter(self, request):
        harness = request["harness"]
        native_id = request.get("harness_session_id")
        if not native_id:
            raise BackendError("codex_control_requires_thread_id" if harness == "codex"
                               else "current_harness_session_id_required")
        try:
            if harness == "codex":
                uuid.UUID(native_id)
                key = request.get("codex_socket")
                if key not in self.adapters:
                    self.adapters[key] = CodexAdapter(CodexRpc(key))
            elif harness == "claude":
                uuid.UUID(native_id)
                key = "claude"
                if key not in self.adapters:
                    self.adapters[key] = ClaudeAdapter()
            elif harness == "t3":
                cli = request.get("t3_cli")
                if not cli:
                    raise BackendError("t3_cli_missing_install_or_set_t3code_cli_path")
                key = ("t3", cli, request.get("t3_home"))
                if key not in self.adapters:
                    self.adapters[key] = T3Adapter(cli, request.get("t3_home"))
            else:
                raise BackendError("harness_control_unsupported")
            await self.adapters[key].attach(request)
        except ValueError:
            raise BackendError(f"invalid_{harness}_thread_id") from None
        except HarnessError as error:
            raise BackendError(str(error)) from None
        if harness == "t3":
            self.remember_harness("t3", {"cli": request["t3_cli"], "home": request.get("t3_home")})
        elif harness == "codex":
            self.remember_harness("codex", {"socket": request.get("codex_socket")})
        return key

    # /spawn runs inside the long-lived service, which has no conversation environment of its
    # own. It reuses the T3 CLI and Codex daemon of the last successful attachment (kept across
    # restarts in harnesses.json), then the service's own environment and the default locations.
    def remember_harness(self, harness, values):
        home = getattr(self.storage, "home", None)
        if home is None:
            return
        known = self.known_harness(None)
        if known.get(harness) != values:
            try:
                write_json(home / "harnesses.json", {**known, harness: values})
            except OSError:
                pass  # Only a hint for /spawn; never fail an attachment over it.

    def known_harness(self, harness):
        """The remembered values for `harness`, or every remembered harness when it is None."""
        home = getattr(self.storage, "home", None)
        try:
            known = read_json(home / "harnesses.json", {}) if home is not None else {}
        except (ValueError, OSError):
            known = {}
        known = known if isinstance(known, dict) else {}
        if harness is None:
            return known
        value = known.get(harness)
        return value if isinstance(value, dict) else {}

    def t3_location(self):
        known = self.known_harness("t3")
        if isinstance(known.get("cli"), str) and Path(known["cli"]).is_file():
            return known["cli"], known.get("home") if isinstance(known.get("home"), str) else None
        installed = Path.home() / ".t3/bin/t3"
        cli = os.environ.get("T3CODE_CLI_PATH") or shutil.which("t3") or (str(installed) if installed.is_file() else None)
        if not cli:
            raise HarnessError("t3_cli_unknown_connect_a_t3_session_first")
        return cli, os.environ.get("T3CODE_HOME")

    def codex_adapter(self):
        socket = self.known_harness("codex").get("socket")
        socket = socket if isinstance(socket, str) else None
        if socket not in self.adapters:
            self.adapters[socket] = CodexAdapter(CodexRpc(socket))
        return socket, self.adapters[socket]

    def t3_adapter(self):
        cli, home = self.t3_location()
        key = ("t3", cli, home)
        if key not in self.adapters:
            self.adapters[key] = T3Adapter(cli, home)
        return cli, home, self.adapters[key]

    async def spawn_options(self, payload):
        """Model choices for /spawn's autocomplete. T3 has no model catalog CLI: free text."""
        harness = payload.get("harness")
        if harness not in SPAWN_HARNESSES:
            raise HarnessError("harness_spawn_unsupported")
        if harness == "t3":
            return {"models": []}
        _, adapter = self.codex_adapter()
        await adapter.rpc.connect()
        return {"models": await adapter.catalog()}

    async def spawn(self, link, payload):
        """Start a new conversation for /spawn and connect it exactly as `swarm connect` would.

        The backend already restricts /spawn to this installation's paired owner; BackendLink
        checks the sender again before calling this."""
        harness = payload.get("harness")
        if harness == "claude":
            raise HarnessError("claude_spawn_unsupported_start_claude_code_locally")
        if harness not in SPAWN_HARNESSES:
            raise HarnessError("harness_spawn_unsupported")
        mode = payload.get("mode") or "solo"
        if mode not in {"solo", "swarm"}:
            raise HarnessError("invalid_request")
        raw = payload.get("path")
        if not isinstance(raw, str) or not raw or len(raw) > 1024 or any(ord(c) < 32 for c in raw):
            raise HarnessError("spawn_path_invalid")
        path = Path(raw)
        if not path.is_absolute():
            raise HarnessError("spawn_path_must_be_absolute")
        if not path.exists():
            raise HarnessError("spawn_path_not_found")
        if not path.is_dir():
            raise HarnessError("spawn_path_not_a_directory")
        workspace = path.resolve()
        try:
            saved = project_settings(workspace)
        except (ValueError, OSError):
            saved = {}
        saved = saved if isinstance(saved, dict) else {}
        prefix = saved.get("session_name_prefix") if isinstance(saved.get("session_name_prefix"), str) else workspace.name
        name = payload.get("name") or f"{prefix or 'agent'}-{harness}"
        project = payload.get("project") or saved.get("project_id") or workspace.name or "default"
        model, effort = payload.get("model") or None, payload.get("reasoning") or None
        for value, limit in ((name, 80), (project, 100), (model, 100), (effort, 40)):
            if value is not None and (not isinstance(value, str) or not value.strip() or len(value) > limit
                                      or not value.isprintable()):
                raise HarnessError("invalid_request")
        request = {"workspace": str(workspace), "project": project, "name": name, "harness": harness,
                   "mode": mode, "control": True, "name_explicit": True, "mode_explicit": True}
        if harness == "t3":
            cli, home, adapter = self.t3_adapter()
            native = await adapter.start(str(workspace), name, model, effort, SPAWN_OPENER)
            request.update(t3_cli=cli, t3_home=home)
        else:
            socket, adapter = self.codex_adapter()
            native = await adapter.start(str(workspace), name, model, effort)
            request["codex_socket"] = socket
        request["harness_session_id"] = native
        try:
            async with asyncio.timeout(20):
                result = await self.connect_session(link, request)
        except TimeoutError:
            raise StartedConversationError("spawn_connect_timed_out") from None
        except (BackendError, HarnessError) as error:
            raise StartedConversationError(str(error)) from None
        session = result["session"]
        registration = session["registration"]
        if session["state"] != "registered" or not registration.get("control"):
            raise StartedConversationError("spawn_registration_failed")
        await self.setup_mcp(link, session)
        mcp = session.get("mcp", {})
        return {"status": "spawned", "sessionId": registration["sessionId"], "name": registration["name"],
                "harness": harness, "projectId": registration["projectId"], "mode": registration["mode"],
                "model": registration.get("model"),
                "mcp": {"ready": bool(mcp.get("ready")), "state": str(mcp.get("state", "unavailable"))[:40],
                        **({"error": str(mcp["error"])[:200]} if mcp.get("error") else {}),
                        **({"server": mcp.get("server") or mcp.get("server_name")}
                           if mcp.get("server") or mcp.get("server_name") else {})}}

    @staticmethod
    async def register_when_connected(link, session):
        if link.state != "connected":
            return
        try:
            await link.register(session)
        except (BackendError, TimeoutError, aiohttp.ClientError):
            session["state"] = "pending"
            if link.ws:
                await link.ws.close()

    def get_link(self, origin):
        if origin not in self.links:
            self.links[origin] = BackendLink(self, origin)
        return self.links[origin]

    async def handle(self, reader, writer):
        try:
            line = await asyncio.wait_for(reader.readline(), 10)
            request = json.loads(line)
            if os.name == "nt":
                supplied = request.pop("_auth", "")
                if not isinstance(supplied, str) or not secrets.compare_digest(supplied, self.storage.auth_token):
                    raise BackendError("unauthorized_local_client")
            result = await self.dispatch(request)
        except BackendError as error:
            result = {"status": "error", "error": str(error)}
        except (ValueError, KeyError, TypeError, aiohttp.ClientError, OSError, TimeoutError):
            # Never include exception strings: HTTP errors can contain credential-bearing headers.
            result = {"status": "error", "error": "request_failed",
                      "hint": "Check arguments, pairing state, and backend availability."}
        try:
            writer.write((json.dumps(result) + "\n").encode())
            await writer.drain()
        except (ConnectionError, OSError):
            pass
        finally:
            writer.close()
            with contextlib.suppress(ConnectionError, OSError):
                await writer.wait_closed()


async def serve(home):
    home = Path(home).expanduser().resolve()
    home.mkdir(parents=True, exist_ok=True, mode=0o700)
    home.chmod(0o700)
    with (home / "connector.lock").open("a") as lock:
        try:
            if os.name == "nt":
                lock.seek(0, os.SEEK_END)
                if lock.tell() == 0:
                    lock.write("\0")
                    lock.flush()
                lock.seek(0)
                msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except (BlockingIOError, OSError):
            raise BackendError("A connector is already running for this home directory.") from None
        storage = Storage(home)
        if os.name != "nt":
            storage.socket.unlink(missing_ok=True)
        else:
            storage.endpoint.unlink(missing_ok=True)
        async with aiohttp.ClientSession(timeout=aiohttp.ClientTimeout(total=15)) as http:
            connector = Connector(storage, http)
            if os.name == "nt":
                server = await asyncio.start_server(connector.handle, "127.0.0.1", 0,
                                                    limit=MAX_LOCAL_REQUEST_BYTES)
                storage.auth_token = secrets.token_urlsafe(32)
                port = server.sockets[0].getsockname()[1]
                write_json(storage.endpoint, {"port": port, "token": storage.auth_token})
            else:
                server = await asyncio.start_unix_server(connector.handle, path=storage.socket,
                                                         limit=MAX_LOCAL_REQUEST_BYTES)
                storage.socket.chmod(0o600)
            stopped = asyncio.Event()
            loop = asyncio.get_running_loop()
            for sig in (signal.SIGINT, signal.SIGTERM):
                if os.name == "nt":
                    signal.signal(sig, lambda *_: loop.call_soon_threadsafe(stopped.set))
                else:
                    loop.add_signal_handler(sig, stopped.set)
            address = f"127.0.0.1:{port}" if os.name == "nt" else str(storage.socket)
            print(json.dumps({"status": "listening", "socket": address}), flush=True)
            monitors = [asyncio.create_task(connector.monitor_claude_channels()),
                        asyncio.create_task(connector.monitor_liveness()),
                        asyncio.create_task(connector.activity.run())]
            try:
                async with server:
                    await stopped.wait()
            finally:
                for monitor in monitors:
                    monitor.cancel()
                await asyncio.gather(*monitors, return_exceptions=True)
                await asyncio.gather(*(link.close() for link in connector.links.values()))
                await asyncio.gather(*(adapter.close() for adapter in connector.adapters.values()))
                if os.name == "nt":
                    storage.endpoint.unlink(missing_ok=True)
                else:
                    storage.socket.unlink(missing_ok=True)
