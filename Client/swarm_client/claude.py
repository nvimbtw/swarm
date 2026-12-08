"""Queue prompts through Claude Code Channels and correlate explicit final replies."""
from collections import deque
from dataclasses import dataclass, field
import json
from pathlib import Path
import shlex
import sys
import time
import uuid

from .harness import HarnessError, prompt_text, validate_queue_options
from .mcp_setup import server_command
from .protocol import MAX_OUTPUT_CHARS
from .storage import read_json, write_json

LEASE_SECONDS = 12
REPLY_SECONDS = 3600


def identity_file(home, receiver):
    return Path(home).expanduser().resolve() / "claude" / (str(uuid.UUID(receiver)) + ".json")


def session_hook(home, receiver, event):
    """Claude provides the actual session ID on every startup, resume and clear."""
    identity = identity_file(home, receiver)
    name = event["hook_event_name"]
    if name == "SessionStart":
        session_id = str(uuid.UUID(event["session_id"]))
        record = {"session_id": session_id, "workspace": str(Path(event["cwd"]).resolve())}
        model = event.get("model")
        if isinstance(model, str) and 0 < len(model) <= 100 and model.isprintable():
            record["model"] = model
        write_json(identity, record)
    elif name == "SessionEnd":
        identity.unlink(missing_ok=True)


@dataclass
class Channel:
    receiver: str | None = None
    expires: float = 0
    verified: bool = False
    probe: str | None = None
    probe_sent: bool = False
    queue: deque = field(default_factory=deque)
    active: tuple | None = None


class ClaudeAdapter:
    def __init__(self):
        self.channels = {}

    @staticmethod
    def available(channel):
        return channel is not None and channel.verified and channel.expires > time.monotonic()

    def channel(self, session):
        channel = self.channels.get(session["registration"]["sessionId"])
        if channel is None:
            raise HarnessError("claude_channel_unavailable")
        return channel

    async def attach(self, session):
        # The Bash environment gives the exact ID, but only a channel round
        # trip proves there is a receiver in the live conversation.
        pass

    async def inspect(self, session):
        """SessionEnd deletes the hook's identity file and /clear replaces it with another
        conversation; either way this conversation has ended unless its channel still answers."""
        path = session.get("claude_identity")
        if not path:
            return {"alive": None}  # Channel hooks never reported this conversation.
        identity = read_json(Path(path), {})
        if identity.get("session_id") == session["harness_session_id"]:
            return {"alive": True, "model": identity.get("model")}
        return {"alive": self.available(self.channels.get(session["registration"]["sessionId"]))}

    async def describe(self, session):
        channel = self.channel(session)
        if not self.available(channel):
            raise HarnessError("claude_channel_unavailable")
        return {"models": [], "deliveryModes": ["queue"]}

    async def submit(self, session, request, emit, is_current, acknowledged):
        validate_queue_options(request)
        await self.describe(session)
        channel = self.channel(session)
        if len(channel.queue) >= 20:
            raise HarnessError("session_queue_full")
        channel.queue.append((request, emit, is_current, acknowledged))
        return {"status": "queued"}

    async def setup_mcp(self, home, session):
        if session.get("mcp", {}).get("resume_command"):
            return session["mcp"]
        command, *args = server_command(home, "claude")
        receiver = str(uuid.uuid4())
        config = json.dumps({"mcpServers": {"swarm": {"command": command, "args": args,
                             "env": {"SWARM_CLAUDE_HOOK_ID": receiver}}}})
        hook = {"type": "command", "command": shlex.join([
            sys.executable, "-m", "swarm_client.cli", "--home", str(home), "claude-session-hook", receiver])}
        settings = json.dumps({"hooks": {name: [{"hooks": [hook]}]
                                        for name in ("SessionStart", "SessionEnd")}})
        return {"ready": False, "state": "restart_with_channel",
                "resume_command": shlex.join([
                    "claude", "--resume", session["harness_session_id"], "--mcp-config", config, "--settings", settings,
                    "--dangerously-load-development-channels", "server:swarm"]),
                "hint": "Exit Claude Code, run the resume command in the same workspace, accept the "
                        "development channel in Claude, then call swarm_status in that conversation. "
                        "The channel probe must complete before Discord delivery is enabled."}

    @staticmethod
    async def reset(channel, receiver=None):
        channel.verified = False
        channel.expires = time.monotonic() + LEASE_SECONDS if receiver else 0
        channel.receiver = receiver
        channel.probe = str(uuid.uuid4()) if receiver else None
        channel.probe_sent = False
        active, channel.active = channel.active, None
        queue, channel.queue = channel.queue, deque()
        if active:
            (_, emit, _, _), _ = active
            await emit({"status": "unknown", "error": "claude_reply_unknown_check_local_session"})
        while queue:
            _, emit, _, _ = queue.popleft()
            await emit({"status": "failed", "error": "claude_channel_unavailable"})

    async def poll(self, session, receiver):
        channel = self.channel(session)
        now = time.monotonic()
        if channel.expires <= now:
            await self.reset(channel, receiver)
        if channel.receiver != receiver:
            raise HarnessError("claude_channel_receiver_conflict")
        channel.expires = now + LEASE_SECONDS
        if not channel.verified:
            if channel.probe_sent:
                return None
            channel.probe_sent = True
            return {"content": "Swarm channel verification. Call swarm_channel_reply with this request_id "
                    "and an empty output. This probe does not post to Discord.",
                    "meta": {"request_id": channel.probe}}
        if channel.active:
            (_, emit, _, _), deadline = channel.active
            if deadline > now:
                return None
            channel.active = None
            await emit({"status": "unknown", "error": "claude_reply_unknown_check_local_session"})
        while channel.queue:
            queued = channel.queue[0]
            request, emit, is_current, acknowledged = queued
            if acknowledged and not acknowledged.is_set():
                return None
            channel.queue.popleft()
            if is_current():
                channel.active = (queued, now + REPLY_SECONDS)
                return {"content": "When the following Discord request is finished, call swarm_channel_reply "
                        "with the request_id and only the shareable final result.\n\n" + prompt_text(request),
                        "meta": {"request_id": request["requestId"]}}
            await emit({"status": "failed", "error": "request_cancelled"})
        return None

    async def reply(self, session, receiver, request_id, output):
        channel = self.channel(session)
        if channel.receiver != receiver or channel.expires <= time.monotonic():
            raise HarnessError("claude_channel_unavailable")
        if not channel.verified and channel.probe_sent and request_id == channel.probe and not output:
            channel.verified = True
            return True
        if not channel.active:
            raise HarnessError("claude_request_not_active")
        (request, emit, _, _), deadline = channel.active
        if request_id != request["requestId"] or deadline <= time.monotonic():
            raise HarnessError("claude_request_not_active")
        channel.active = None
        await emit({"status": "completed", "output": output[-MAX_OUTPUT_CHARS:],
                    "truncated": len(output) > MAX_OUTPUT_CHARS})
        return False

    async def close(self):
        pass
