import asyncio
import json
import os
import uuid
from types import SimpleNamespace
from pathlib import Path
import stat
import subprocess
import shlex
import sys
import tempfile
import unittest
from unittest.mock import AsyncMock

import aiohttp

from swarm_client.claude import session_hook
from swarm_client.cli import rpc
from swarm_client.harness import IDENTITY_ENV
from swarm_client.storage import backend_origin, stable_session_id
from swarm_client.backend import BackendError, BackendLink
from swarm_client.service import Connector
from swarm_client.mcp_setup import AGENT_TOOLS
from swarm_client.workspace_tools import WORKSPACE_TOOLS
from fixtures.codex_daemon import CodexDaemon


ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "Backend/Swarm.Server.Tests/bin/Debug/net10.0/Swarm.Server.Tests.dll"


class ConfigurationTests(unittest.TestCase):
    def test_python_alias_must_belong_to_same_environment(self):
        from swarm_client.mcp_setup import same_interpreter

        with tempfile.TemporaryDirectory() as directory:
            env = Path(directory)
            interpreter = env / "python3"
            interpreter.symlink_to(sys.executable)
            alias = env / "python"
            alias.symlink_to(interpreter)
            other = env / "another-env" / "python"
            other.parent.mkdir()
            other.symlink_to(interpreter)
            self.assertTrue(same_interpreter(str(alias), str(interpreter)))
            self.assertFalse(same_interpreter(str(other), str(interpreter)))

    def test_credentials_require_trusted_origin(self):
        self.assertEqual(backend_origin("http://localhost:5142/"), "http://localhost:5142")
        self.assertEqual(backend_origin("https://swarm.example"), "https://swarm.example")
        for value in ["http://192.168.1.2:5142", "https://user:secret@example.com",
                      "https://example.com/path", "https://example.com?token=secret"]:
            with self.assertRaises(ValueError):
                backend_origin(value)


class IncomingRequestTests(unittest.IsolatedAsyncioTestCase):
    async def test_results_keep_prompt_context_when_backend_has_no_public_receipt(self):
        class Socket:
            closed = False
            def __init__(self): self.messages = []
            async def send_str(self, value): self.messages.append(json.loads(value))
        ws = Socket()
        link = BackendLink.__new__(BackendLink)
        link.ws, link.send_lock = ws, asyncio.Lock()
        request = {"requestId": str(uuid.uuid4()), "sessionId": str(uuid.uuid4()), "prompt": "Run tests\nThen explain"}
        update = {"status": "completed", "output": "All tests passed."}
        await link.publish_agent_update(ws, request, update)
        self.assertIn("> Run tests\n> Then explain", ws.messages[-1]["payload"]["output"])
        await link.publish_agent_update(ws, {**request, "promptMessageId": "789"}, update)
        self.assertEqual(ws.messages[-1]["payload"]["output"], "All tests passed.")
        self.assertEqual(update["output"], "All tests passed.")

    async def test_duplicate_requests_share_one_submission(self):
        class Adapter:
            calls = 0
            async def submit(self, *args):
                self.calls += 1
                await asyncio.sleep(0.01)
                return {"status": "queued"}
        class Socket:
            closed = False
            messages = []
            async def send_str(self, text):
                self.messages.append(json.loads(text))
        adapter, ws = Adapter(), Socket()
        link = BackendLink.__new__(BackendLink)
        link.origin, link.ws = "https://test.example", ws
        link.send_lock, link.handled = asyncio.Lock(), {}
        link.service = SimpleNamespace(adapters={None: adapter}, storage=SimpleNamespace(
            credentials={link.origin: {"ownerId": "owner"}}))
        session_id, request_id = str(uuid.uuid4()), str(uuid.uuid4())
        link.sessions = {session_id: {"registration": {"control": True, "mode": "solo"}}}
        message = {"id": request_id, "type": "agent.submit", "payload": {
            "requestId": request_id, "sessionId": session_id, "senderId": "owner",
            "prompt": "hello", "delivery": "queue"}}
        await asyncio.gather(link.agent_request(ws, message), link.agent_request(ws, message))
        self.assertEqual(adapter.calls, 1)
        self.assertEqual(len(ws.messages), 2)
        self.assertEqual(ws.messages[0], ws.messages[1])


class SessionToolRequestTests(unittest.IsolatedAsyncioTestCase):
    async def test_ambiguous_native_binding_is_rejected(self):
        sessions = {str(i): {"workspace": "/project", "harness_session_id": "native",
                             "state": "registered", "registration": {"sessionId": str(i)}} for i in range(2)}
        link = SimpleNamespace(sessions=sessions, request=AsyncMock())
        connector = Connector(None, None)
        with self.assertRaisesRegex(BackendError, "ambiguous"):
            await connector.session_tool(link, {"kind": "discord.read", "channelId": "123",
                "harness_session_id": "native", "workspace": "/project"})
        link.request.assert_not_awaited()

    async def test_uncertain_send_is_not_retried_or_rebound(self):
        link = SimpleNamespace(sessions={"one": {"state": "registered", "registration": {"sessionId": "one"}}},
            request=AsyncMock(side_effect=BackendError("connection_lost")))
        connector = Connector(None, None)
        with self.assertRaisesRegex(BackendError, "chat_delivery_unknown_check_discord"):
            await connector.session_tool(link, {"session_id": "one", "kind": "discord.send",
                "channelId": "123", "content": "result", "sessionId": "forged"})
        link.request.assert_awaited_once_with("discord.send", {
            "channelId": "123", "content": "result", "sessionId": "one"})

    async def test_reaction_fields_cannot_override_identity_or_add_a_replay_id(self):
        link = SimpleNamespace(sessions={"one": {"state": "registered", "registration": {"sessionId": "one"}}},
            request=AsyncMock(side_effect=BackendError("connection_lost")))
        connector = Connector(None, None)
        with self.assertRaisesRegex(BackendError, "^connection_lost$"):
            await connector.session_tool(link, {"session_id": "one", "kind": "discord.react",
                "channelId": "123", "messageId": "5", "emoji": "👩🏽‍💻",
                "sessionId": "forged", "ownerId": "another", "requestId": "replay"})
        link.request.assert_awaited_once_with("discord.react", {
            "channelId": "123", "messageId": "5", "emoji": "👩🏽‍💻", "sessionId": "one"})

    async def test_workspace_fields_cannot_override_session_project_or_author(self):
        link = SimpleNamespace(sessions={"one": {"state": "registered", "registration": {"sessionId": "one"}}},
            request=AsyncMock(return_value={"payload": {"item": {"id": 1}}}))
        connector = Connector(None, None)
        result = await connector.session_tool(link, {"operation": "workspace", "session_id": "one",
            "kind": "workspace.initiative.create", "summary": "Epic", "labels": ["area:x"], "sessionId": "forged",
            "projectId": "other", "authorMemberId": 999})
        self.assertEqual(result["item"]["id"], 1)
        link.request.assert_awaited_once_with("workspace.initiative.create",
                                              {"sessionId": "one", "summary": "Epic", "labels": ["area:x"]})

    async def test_jira_backed_items_have_no_delete_operation(self):
        self.assertIn("document_delete", WORKSPACE_TOOLS)
        self.assertFalse({"initiative_delete", "work_item_delete"} & WORKSPACE_TOOLS)
        self.assertTrue({"initiative_thread", "work_item_thread"} <= WORKSPACE_TOOLS)
        link = SimpleNamespace(sessions={"one": {"state": "registered", "registration": {"sessionId": "one"}}},
            request=AsyncMock())
        for kind in ("workspace.initiative.delete", "workspace.work_item.delete"):
            with self.assertRaisesRegex(BackendError, "invalid_tool_operation"):
                await Connector(None, None).session_tool(link, {"session_id": "one", "kind": kind, "key": "SWARM-1"})
        link.request.assert_not_awaited()

    async def test_uncertain_workspace_write_is_not_retried(self):
        link = SimpleNamespace(sessions={"one": {"state": "registered", "registration": {"sessionId": "one"}}},
            request=AsyncMock(side_effect=BackendError("connection_lost")))
        connector = Connector(None, None)
        with self.assertRaisesRegex(BackendError, "workspace_delivery_unknown_read_before_retry"):
            await connector.session_tool(link, {"session_id": "one", "kind": "workspace.document.create", "title": "Design"})
        self.assertEqual(link.request.await_count, 1)

    async def test_auto_binding_rejects_the_same_thread_in_multiple_backends(self):
        connector = Connector(None, None)
        session = {"harness_session_id": "native", "registration": {"harness": "codex"}}
        connector.links = {"first": SimpleNamespace(sessions={"one": session}),
                           "second": SimpleNamespace(sessions={"two": session})}
        with self.assertRaisesRegex(BackendError, "ambiguous"):
            await connector.dispatch({"operation": "mcp-status", "auto": True, "harness_session_id": "native"})


class StableSessionIdTests(unittest.IsolatedAsyncioTestCase):
    def storage(self, owner="owner"):
        return SimpleNamespace(config={"machine_id": "machine"},
                               credentials={"https://swarm.example": {"ownerId": owner}})

    @staticmethod
    def link():
        return SimpleNamespace(origin="https://swarm.example", sessions={}, lock=asyncio.Lock(),
                               state="disconnected", ws=None)

    @staticmethod
    def connect(connector, link, native="thread-1", **extra):
        return connector.connect_session(link, {"workspace": "/project", "project": "swarm", "name": "Swarm-t3",
            "harness": "t3", "mode": "solo", "harness_session_id": native, "control": False, **extra})

    def test_id_is_derived_from_conversation_identity_and_scoped(self):
        base = ("machine", "owner", "https://swarm.example", "t3", "thread-1")
        first = stable_session_id(*base)
        self.assertEqual(first, stable_session_id(*base))
        self.assertEqual(str(uuid.UUID(first)), first)
        for index, other in enumerate(["other-machine", "other-owner", "https://other.example", "codex", "thread-2"]):
            changed = list(base)
            changed[index] = other
            self.assertNotEqual(first, stable_session_id(*changed))

    async def test_reconnect_and_connector_restart_keep_the_session_id(self):
        storage = self.storage()
        link = self.link()
        first = (await self.connect(Connector(storage, None), link))["session"]["registration"]["sessionId"]
        again = (await self.connect(Connector(storage, None), link))["session"]["registration"]["sessionId"]
        self.assertEqual(first, again)
        self.assertEqual(len(link.sessions), 1)
        # A restarted connector has no memory of the conversation, yet derives the same ID.
        restarted = (await self.connect(Connector(storage, None), self.link()))["session"]
        self.assertEqual(restarted["registration"]["sessionId"], first)
        other = (await self.connect(Connector(storage, None), link, native="thread-2"))["session"]
        self.assertNotEqual(other["registration"]["sessionId"], first)

    async def test_same_conversation_in_another_project_updates_one_registration(self):
        connector, link = Connector(self.storage(), None), self.link()
        first = (await self.connect(connector, link))["session"]
        moved = (await self.connect(connector, link, project="other", workspace="/other", name="Other-t3"))["session"]
        self.assertIs(first, moved)
        self.assertEqual(len(link.sessions), 1)
        self.assertEqual((moved["workspace"], moved["registration"]["projectId"], moved["registration"]["name"]),
                         ("/other", "other", "Other-t3"))

    async def test_without_a_conversation_id_each_registration_is_separate(self):
        connector, link = Connector(self.storage(), None), self.link()
        first = (await self.connect(connector, link, native=None))["session"]
        second = (await self.connect(connector, link, native=None))["session"]
        self.assertNotEqual(first["registration"]["sessionId"], second["registration"]["sessionId"])


class LivenessTests(unittest.IsolatedAsyncioTestCase):
    async def test_ended_conversations_are_unregistered_and_models_refreshed(self):
        class Adapter:
            def __init__(self): self.states = {}
            async def inspect(self, session): return self.states[session["harness_session_id"]]
        adapter = Adapter()
        connector = Connector(None, None)
        connector.adapters = {"key": adapter}
        link = SimpleNamespace(sessions={}, lock=asyncio.Lock(), state="connected", ws=None,
                               request=AsyncMock(return_value={}), register=AsyncMock())
        connector.links = {"origin": link}
        def add(native, control_requested=True):
            link.sessions[native] = {"registration": {"sessionId": native, "harness": "t3", "model": "old"},
                                     "harness_session_id": native, "adapter_key": "key",
                                     "control_requested": control_requested, "state": "registered"}
        for native in ("ended", "live", "unknown", "manual"):
            add(native, control_requested=native != "manual")
        adapter.states = {"ended": {"alive": False}, "live": {"alive": True, "model": "claude-opus-5-5"},
                          "unknown": {"alive": None}, "manual": {"alive": False}}
        await connector.check_liveness()
        self.assertEqual(set(link.sessions), {"live", "unknown", "manual"})
        link.request.assert_awaited_once_with("session.unregister", {"sessionId": "ended"})
        self.assertEqual(link.sessions["live"]["registration"]["model"], "claude-opus-5-5")
        link.register.assert_awaited_once_with(link.sessions["live"])
        # An adapter that fails is "unknown", never a reason to drop the session.
        adapter.states = {}
        await connector.check_liveness()
        self.assertEqual(set(link.sessions), {"live", "unknown", "manual"})

    async def test_t3_inspect_distinguishes_ended_threads_from_cli_failures(self):
        from swarm_client.t3 import T3Adapter
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            executable = root / "t3"
            executable.write_text(f"#!{sys.executable}\n" +
                                  (Path(__file__).parent / "fixtures/t3_cli.py").read_text())
            executable.chmod(0o700)
            state = root / "t3_state.json"
            session = {"harness_session_id": "thread:1", "workspace": directory}
            adapter = T3Adapter(str(executable), None)
            def configure(**extra):
                state.write_text(json.dumps({"id": "thread:1", "workspace": directory, **extra}))
            configure(model="gpt-6.2-sol")
            self.assertEqual(await adapter.inspect(session), {"alive": True, "model": "gpt-6.2-sol"})
            for flag in ("settled", "archived"):
                configure(**{flag: True})
                self.assertFalse((await adapter.inspect(session))["alive"])
            configure(gone=True)
            self.assertEqual(await adapter.inspect(session), {"alive": False})
            state.write_text("not json")  # The CLI crashes: unknown, not ended.
            self.assertEqual(await Connector.inspect(adapter, session), {"alive": None})


@unittest.skipUnless(FIXTURE.exists(), "Build Backend/Swarm.Server.Tests first")
class ConnectorIntegrationTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.home = Path(self.temp.name) / "state"
        self.backend = await asyncio.create_subprocess_exec(
            "dotnet", str(FIXTURE), "--serve", stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.origin = (await asyncio.wait_for(self.backend.stdout.readline(), 15)).decode().strip()
        self.assertTrue(self.origin.startswith("http://127.0.0.1:"), self.origin)
        self.daemon = await CodexDaemon(Path(self.temp.name)).start()
        # T3CODE_CLI_PATH/T3CODE_HOME would let /spawn reach a real T3 installation: tests use the fixture CLI.
        self.environment = {key: value for key, value in os.environ.items()
                            if key not in IDENTITY_ENV.values() and not key.startswith("T3CODE_")}
        await self.start_service()
        self.http = aiohttp.ClientSession()

    async def start_service(self):
        environment = {**self.environment, "CODEX_HOME": self.temp.name, "SWARM_LIVENESS_SECONDS": "0.3"}
        self.service = await asyncio.create_subprocess_exec(
            sys.executable, "-m", "swarm_client.cli", "--home", str(self.home), "serve",
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=environment)
        ready = await asyncio.wait_for(self.service.stdout.readline(), 10)
        self.assertEqual(json.loads(ready)["status"], "listening")

    async def asyncTearDown(self):
        await self.http.close()
        for process in (self.service, self.backend):
            if process.returncode is None:
                process.terminate()
            try:
                await asyncio.wait_for(process.wait(), 10)
            except TimeoutError:
                process.kill()
                await process.wait()
            errors = (await process.stderr.read()).decode()
            self.assertNotIn("Traceback", errors)
        await self.daemon.close()
        self.temp.cleanup()

    async def call(self, operation, **kwargs):
        return await rpc(self.home, {"operation": operation, "backend": self.origin, **kwargs})

    async def pair(self):
        challenge = await self.call("pair-start")
        pairing_id = challenge["discord_command"].split(":")[-1]
        async with self.http.post(self.origin + "/test/approve/" + pairing_id) as response:
            code = (await response.json())["code"]
        result = await self.call("pair-complete", code=code)
        self.assertEqual(result["status"], "authenticated")
        self.assertNotIn("token", json.dumps(result))

    async def eventually(self, predicate):
        for _ in range(120):
            status = await self.call("status")
            if predicate(status):
                return status
            await asyncio.sleep(0.1)
        self.fail(f"State did not converge: {status}")

    async def test_two_sessions_pairing_reconnect_and_independent_disconnect(self):
        async with self.http.get(self.origin + "/ws/sessions") as response:
            self.assertEqual(response.status, 401)
        self.assertEqual((await self.call("sessions"))["status"], "pairing_required")
        await self.pair()
        self.assertEqual(stat.S_IMODE((self.home / "credentials.json").stat().st_mode), 0o600)
        self.assertEqual(stat.S_IMODE((self.home / "connector.sock").stat().st_mode), 0o600)
        for index in range(2):
            result = await self.call("connect", name=f"agent-{index}", project="swarm", harness="codex",
                                     mode="solo", workspace=f"/project/{index}", harness_session_id=f"thread-{index}")
            self.assertIn(result["status"], ("pending", "registered"))
        status = await self.eventually(lambda s: len(s["backends"][0]["sessions"]) == 2 and
                                      all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))
        sessions = status["backends"][0]["sessions"]
        reused = await self.call("connect", name="agent-0", project="swarm", harness="codex", mode="solo",
                                 workspace="/project/0", harness_session_id="thread-0")
        self.assertEqual(reused["session"]["registration"]["sessionId"], sessions[0]["registration"]["sessionId"])
        remote = await self.call("sessions")
        self.assertEqual(len(remote["payload"]), 2)
        self.assertEqual(len({s["connectionId"] for s in remote["payload"]}), 1)
        self.assertNotIn("workspace", json.dumps(remote))
        self.assertEqual(remote["payload"][0]["identity"]["ownerId"], "discord-test-owner")
        old_connection = remote["payload"][0]["connectionId"]
        async with self.http.post(self.origin + "/test/drop-connections") as response:
            self.assertEqual(response.status, 200)
        for _ in range(120):
            await asyncio.sleep(0.1)
            remote = await self.call("sessions")
            if remote.get("payload") and len(remote["payload"]) == 2 and remote["payload"][0]["connectionId"] != old_connection:
                break
        else:
            self.fail("Transport reconnect did not restore both sessions")
        # Re-pair swaps the WebSocket and re-registers retained local sessions.
        await self.pair()
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))
        await self.call("disconnect", session_id=sessions[0]["registration"]["sessionId"])
        remote = await self.call("sessions")
        self.assertEqual(len(remote["payload"]), 1)
        self.assertEqual(remote["payload"][0]["name"], "agent-1")
        # A backend restart loses in-memory credentials and requires pairing again.
        self.backend.terminate()
        await self.backend.wait()
        self.backend = await asyncio.create_subprocess_exec(
            "dotnet", str(FIXTURE), "--serve", "--test-url", self.origin,
            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.assertEqual((await asyncio.wait_for(self.backend.stdout.readline(), 15)).decode().strip(), self.origin)
        await self.eventually(lambda s: s["backends"][0]["state"] == "pairing_required")
        await self.pair()
        await self.eventually(lambda s: s["backends"][0]["state"] == "connected" and
                              s["backends"][0]["sessions"][0]["state"] == "registered")
        # A second service must not remove the original service's socket.
        duplicate = await asyncio.create_subprocess_exec(
            sys.executable, "-m", "swarm_client.cli", "--home", str(self.home), "serve", stdout=subprocess.PIPE)
        output, _ = await duplicate.communicate()
        self.assertNotEqual(duplicate.returncode, 0)
        self.assertEqual(json.loads(output)["status"], "error")
        self.assertEqual((await self.call("status"))["status"], "running")
        self.service.terminate()
        await self.service.wait()
        async with self.http.get(self.origin + "/diagnostics") as response:
            diagnostics = await response.json()
        self.assertEqual(len(diagnostics["activeConnections"]), 0)

    async def test_discord_routing_queue_inject_access_and_results_share_one_socket(self):
        await self.pair()
        sessions = []
        for index, mode in enumerate(["solo", "swarm"]):
            connected = await self.call("connect", name=f"controlled-{index}", project="swarm",
                harness="codex", mode=mode, workspace=self.temp.name,
                harness_session_id=str(uuid.uuid4()), control=True)
            self.assertNotEqual(connected["status"], "error", connected)
            sessions.append(connected["session"]["registration"]["sessionId"])
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))
        remote = await self.call("sessions")
        self.assertEqual(len({s["connectionId"] for s in remote["payload"]}), 1)
        async with self.http.get(self.origin + "/test/agent/other-user") as response:
            self.assertEqual([s["sessionId"] for s in await response.json()], [sessions[1]])
        async def send(sender, session, **extra):
            async with self.http.post(self.origin + "/test/agent/" + sender, json={
                "sessionId": session, "prompt": "Hello from Discord 🌍", **extra}) as response:
                return response.status, await response.json()
        status, result = await send("other-user", sessions[0])
        self.assertEqual(status, 400)
        self.assertIn("not_allowed", result["error"])
        busy = Path(self.temp.name) / "busy"
        busy.touch()
        queued = []
        for sender, session in [("discord-test-owner", sessions[0]), ("other-user", sessions[1])]:
            status, result = await send(sender, session, model="test-model", reasoning="high")
            self.assertEqual(status, 200, result)
            self.assertEqual(result["status"], "queued", result)
            queued.append(result["requestId"])
        status, injected = await send("other-user", sessions[1], delivery="inject")
        self.assertEqual(injected["status"], "injected", injected)
        # Local CLI operations remain responsive while two requests wait for idle.
        self.assertEqual(len((await self.call("sessions"))["payload"]), 2)
        busy.unlink()
        for _ in range(100):
            async with self.http.get(self.origin + "/test/agent-events") as response:
                events = await response.json()
            completed = [x for x in events if x["update"]["status"] == "completed"]
            if len(completed) == 2:
                break
            await asyncio.sleep(0.05)
        else:
            self.fail(str(events))
        self.assertEqual({x["update"]["requestId"] for x in completed}, set(queued))
        for event in completed:
            self.assertEqual(event["destination"]["channelId"], 123)
            self.assertIn("Hello from Discord 🌍", event["update"]["output"])
        # Disconnecting a registration cancels its not-yet-delivered work.
        busy.touch()
        _, waiting = await send("discord-test-owner", sessions[0])
        await self.call("disconnect", session_id=sessions[0])
        busy.unlink()
        for _ in range(100):
            async with self.http.get(self.origin + "/test/agent-events") as response:
                events = await response.json()
            cancelled = [x for x in events if x["update"]["requestId"] == waiting["requestId"]]
            if cancelled:
                break
            await asyncio.sleep(0.02)
        self.assertEqual(cancelled[-1]["update"]["status"], "failed")
        self.assertEqual(cancelled[-1]["update"]["error"], "request_cancelled")

    async def wait_for_events(self, predicate):
        for _ in range(200):
            async with self.http.get(self.origin + "/test/agent-events") as response:
                events = [x["update"] for x in await response.json()]
            if found := [x for x in events if predicate(x)]:
                return found
            await asyncio.sleep(0.05)
        self.fail(f"No matching agent event: {events}")

    async def test_agents_send_requests_to_swarm_agents_and_collect_results(self):
        await self.pair()
        sessions = {}
        for name, mode in [("lead", "swarm"), ("helper", "swarm"), ("private", "solo")]:
            connected = await self.call("connect", name=name, project="swarm", harness="codex", mode=mode,
                workspace=self.temp.name, harness_session_id=str(uuid.uuid4()), control=True)
            self.assertNotEqual(connected["status"], "error", connected)
            sessions[name] = connected["session"]["registration"]["sessionId"]
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))

        async def agent(caller, kind, **fields):
            reply = await self.call("agent", session_id=sessions[caller], kind=kind, **fields)
            return reply["result"] if reply["status"] == "ok" else reply

        listed = await agent("lead", "agent.list")
        self.assertEqual([x["name"] for x in listed["sessions"]], ["helper"], listed)
        self.assertEqual((await agent("private", "agent.list"))["error"], "agent_requests_need_swarm_mode")
        for target, error in [("private", "target_session_not_in_swarm_mode"), ("lead", "cannot_send_to_own_session")]:
            refused = await agent("lead", "agent.send", targetSessionId=sessions[target], prompt="hi")
            self.assertEqual(refused["error"], error)
        # Tool arguments cannot pick the calling session.
        spoofed = await agent("private", "agent.send", targetSessionId=sessions["helper"], prompt="hi",
                              sessionId=sessions["lead"])
        self.assertEqual(spoofed["error"], "agent_requests_need_swarm_mode")

        sent = await agent("lead", "agent.send", targetSessionId=sessions["helper"], prompt="Delegated hello 🌍",
                           channelId="123", notify=True)
        self.assertEqual(sent["status"], "queued", sent)
        self.assertEqual((sent["target"]["name"], sent["channelId"], sent["receiptMessageId"]), ("helper", "123", "900"))
        async with self.http.get(self.origin + "/test/chat-sent") as response:
            receipt = (await response.json())[-1]
        self.assertEqual(receipt["content"], "lead → helper: Delegated hello 🌍")
        self.assertEqual(receipt["attribution"]["sessionId"], sessions["lead"])

        done = (await self.wait_for_events(lambda x: x["requestId"] == sent["requestId"] and x["status"] != "started"))[0]
        self.assertEqual(done["status"], "completed")
        self.assertIn("[Swarm agent request " + sent["requestId"], done["output"])
        self.assertIn('from agent "lead"', done["output"])
        self.assertIn("Delegated hello 🌍", done["output"])
        result = await agent("lead", "agent.result", requestId=sent["requestId"])
        self.assertTrue(result["done"], result)
        self.assertEqual((result["status"], result["target"]["name"]), ("completed", "helper"))
        self.assertIn("Delegated hello 🌍", result["output"])
        self.assertEqual((await agent("helper", "agent.result", requestId=sent["requestId"]))["error"],
                         "agent_request_not_found")
        recent = await agent("lead", "agent.result")
        self.assertEqual([x["requestId"] for x in recent["requests"]], [sent["requestId"]])
        # notify_on_completion prompts the requester with the answer, which it then completes as usual.
        woken = (await self.wait_for_events(lambda x: x["sessionId"] == sessions["lead"] and x["status"] == "completed"))[0]
        self.assertIn("[Swarm agent result", woken["output"])
        self.assertIn("finished with status: completed", woken["output"])

        # A chain may not loop back to an agent that is already part of it.
        busy = Path(self.temp.name) / "busy"
        busy.touch()
        status, root = await self.submit_harness_prompt(sessions["lead"], "Plan the release")
        self.assertEqual((status, root["status"]), (200, "queued"), root)
        child = await agent("lead", "agent.send", targetSessionId=sessions["helper"], prompt="Write the notes",
                            parentRequestId=root["requestId"])
        self.assertEqual((child["status"], child["parentRequestId"]), ("queued", root["requestId"]), child)
        # The parent's channel is the default destination.
        self.assertEqual(child["channelId"], "123")
        loop = await agent("helper", "agent.send", targetSessionId=sessions["lead"], prompt="Ask back")
        self.assertEqual(loop["error"], "agent_request_cycle")
        stale = await agent("lead", "agent.send", targetSessionId=sessions["helper"], prompt="x",
                            parentRequestId=str(uuid.uuid4()))
        self.assertEqual(stale["error"], "parent_request_not_active")
        busy.unlink()
        await self.wait_for_events(lambda x: x["requestId"] == child["requestId"] and x["status"] == "completed")

    async def test_agents_cannot_carry_a_request_to_a_session_its_sender_may_not_prompt(self):
        await self.pair()
        sessions = {}
        for name, project in [("bridge", "other"), ("helper", "swarm")]:
            connected = await self.call("connect", name=name, project=project, harness="codex", mode="swarm",
                workspace=self.temp.name, harness_session_id=str(uuid.uuid4()), control=True)
            sessions[name] = connected["session"]["registration"]["sessionId"]
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))

        async def send():
            reply = await self.call("agent", session_id=sessions["bridge"], kind="agent.send",
                                    targetSessionId=sessions["helper"], prompt="Run the deploy")
            return reply["result"] if reply["status"] == "ok" else reply

        busy = Path(self.temp.name) / "busy"
        busy.touch()
        # "outsider" belongs to the "other" project only, so it may prompt bridge but not helper.
        status, queued = await self.submit_harness_prompt(sessions["bridge"], "Ask helper to deploy", sender="outsider")
        self.assertEqual((status, queued["status"]), (200, "queued"), queued)
        self.assertEqual((await send())["error"], "requesting_person_not_allowed_on_target")
        listed = await self.call("agent", session_id=sessions["bridge"], kind="agent.list")
        self.assertEqual(listed["result"]["sessions"], [])
        busy.unlink()
        await self.wait_for_events(lambda x: x["requestId"] == queued["requestId"] and x["status"] == "completed")
        # Once the outsider's request is finished, the owner's own authority applies again.
        self.assertEqual((await send())["status"], "queued")

    async def test_agent_tools_over_stdio_mcp(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        await self.pair()
        ids = {}
        for name in ("caller", "worker"):
            native = str(uuid.uuid4())
            connected = await self.call("connect", name=name, project="swarm", harness="codex", mode="swarm",
                workspace=self.temp.name, harness_session_id=native, control=True)
            ids[name] = (native, connected["session"]["registration"]["sessionId"])
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))
        params = StdioServerParameters(command=sys.executable, args=[
            "-m", "swarm_client.cli", "--home", str(self.home), "mcp", "--backend", self.origin,
            "--workspace", self.temp.name, "--harness-session-id", ids["caller"][0]], env=self.environment)
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as client:
                await client.initialize()
                tools = {tool.name for tool in (await client.list_tools()).tools}
                self.assertTrue({"agent_list_sessions", "agent_send_request", "agent_get_result"} <= tools)
                listed = json.loads((await client.call_tool("agent_list_sessions")).content[0].text)
                self.assertEqual([x["sessionId"] for x in listed["sessions"]], [ids["worker"][1]])
                sent = await client.call_tool("agent_send_request", {
                    "session_id": ids["worker"][1], "prompt": "Summarise the diff", "wait_seconds": 20})
                self.assertFalse(sent.isError, sent.content)
                sent = json.loads(sent.content[0].text)
                self.assertTrue(sent["result"]["done"], sent)
                self.assertIn("Summarise the diff", sent["result"]["output"])
                # Prompted locally: nothing is posted to Discord.
                self.assertIsNone(sent["channelId"])
                again = json.loads((await client.call_tool("agent_get_result",
                                                           {"request_id": sent["requestId"]})).content[0].text)
                self.assertEqual(again["status"], "completed")

    async def test_ask_question_over_stdio_mcp_and_resume_on_the_answer(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        await self.pair()
        native = str(uuid.uuid4())
        connected = await self.call("connect", name="asker", project="swarm", harness="codex", mode="swarm",
            workspace=self.temp.name, harness_session_id=native, control=True)
        session_id = connected["session"]["registration"]["sessionId"]
        await self.eventually(lambda s: all(x["state"] == "registered" for x in s["backends"][0]["sessions"]))
        params = StdioServerParameters(command=sys.executable, args=[
            "-m", "swarm_client.cli", "--home", str(self.home), "mcp", "--backend", self.origin,
            "--workspace", self.temp.name, "--harness-session-id", native], env=self.environment)
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as client:
                await client.initialize()
                tools = {tool.name: tool for tool in (await client.list_tools()).tools}
                self.assertIn("discord_ask_question", tools)
                self.assertIn("new prompt", tools["discord_ask_question"].description.lower())
                # Prompted locally: the question goes to the project's #agents channel, which the fake
                # chat service doesn't let the owner post in, so nothing is posted.
                local = await client.call_tool("discord_ask_question", {"question": "Anyone?"})
                self.assertTrue(local.isError)
                self.assertIn("discord_access_denied", local.content[0].text)
                too_many = await client.call_tool("discord_ask_question", {
                    "question": "Pick", "options": ["1", "2", "3", "4", "5", "6"], "channel_id": "123"})
                self.assertTrue(too_many.isError)
                asked = await client.call_tool("discord_ask_question", {
                    "question": "OAuth or passwords?", "options": ["OAuth", "Passwords"], "channel_id": "123"})
                self.assertFalse(asked.isError, asked.content)
                asked = json.loads(asked.content[0].text)
        self.assertEqual((asked["status"], asked["channelId"]), ("open", "123"), asked)
        async with self.http.get(self.origin + "/test/questions") as response:
            posted = (await response.json())[-1]
        self.assertEqual((posted["questionId"], posted["sessionId"], posted["options"]),
                         (asked["questionId"], session_id, ["OAuth", "Passwords"]))

        # A project member answers; the agent is prompted with the answer and its result is published.
        async with self.http.post(f"{self.origin}/test/question/{asked['questionId']}/answer/other-user",
                                  data="Use OAuth") as response:
            answered = await response.json()
        self.assertTrue(answered["accepted"], answered)
        done = (await self.wait_for_events(lambda x: x["sessionId"] == session_id and x["status"] == "completed"))[0]
        self.assertIn(f"to your question {asked['questionId']}; answered by Discord user other-user", done["output"])
        self.assertIn(f"[Swarm answer to question {asked['questionId']} from other-user] Use OAuth", done["output"])
        self.assertIn("> OAuth or passwords?", done["output"])
        async with self.http.post(f"{self.origin}/test/question/{asked['questionId']}/answer/discord-test-owner",
                                  data="Passwords") as response:
            self.assertIn("already answered", (await response.json())["message"])

    async def test_cli_defaults_to_verified_control_and_reports_readiness(self):
        await self.pair()
        thread_id = str(uuid.uuid4())
        async def cli(*extra, thread_env=thread_id):
            env = dict(self.environment)
            if thread_env:
                env["CODEX_THREAD_ID"] = thread_env
            process = await asyncio.create_subprocess_exec(sys.executable, "-m", "swarm_client.cli",
                "--home", str(self.home), "connect", "--backend", self.origin,
                "--workspace", self.temp.name, "--harness", "codex", "--project", "swarm",
                *extra, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
            output, error = await process.communicate()
            self.assertFalse(error, error.decode())
            return process.returncode, json.loads(output)
        code, controlled = await cli()
        self.assertEqual(code, 0, controlled)
        self.assertTrue(controlled["delivery"]["ready"])
        self.assertTrue(controlled["mcp"]["ready"], controlled)
        self.assertTrue(controlled["session"]["registration"]["control"])
        self.assertEqual(controlled["session"]["harness_session_id"], thread_id)
        code, missing_id = await cli(thread_env=None)
        self.assertNotEqual(code, 0)
        self.assertEqual(missing_id["error"], "codex_control_requires_thread_id")
        code, metadata = await cli("--registration-only")
        self.assertEqual(code, 0, metadata)
        self.assertFalse(metadata["delivery"]["ready"])
        self.assertEqual(metadata["delivery"]["state"], "registration_only")
        self.assertEqual(metadata["session"]["registration"]["sessionId"],
                         controlled["session"]["registration"]["sessionId"])

    async def submit_harness_prompt(self, session_id, prompt, sender="discord-test-owner", **extra):
        async with self.http.post(self.origin + "/test/agent/" + sender, json={
            "sessionId": session_id, "prompt": prompt, **extra,
        }) as response:
            return response.status, await response.json()

    async def terminal_event(self, request_id):
        for _ in range(100):
            async with self.http.get(self.origin + "/test/agent-events") as response:
                events = await response.json()
            for item in events:
                if item["update"]["requestId"] == request_id and item["update"]["status"] != "started":
                    return item["update"]
            await asyncio.sleep(0.05)
        self.fail(f"No terminal event for {request_id}")

    async def test_t3_control_uses_exact_thread_and_correlates_results_without_replay(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        await self.pair()
        workspace = Path(self.temp.name)
        thread_id = "thread:project:" + str(uuid.uuid4())
        executable = workspace / "t3"
        fixture = (Path(__file__).parent / "fixtures/t3_cli.py").read_text()
        executable.write_text(f"#!{sys.executable}\n" + fixture)
        executable.chmod(0o700)
        state = workspace / "t3_state.json"
        state.write_text(json.dumps({"id": thread_id, "workspace": str(workspace), "model": "claude-opus-5-5"}))
        process = await asyncio.create_subprocess_exec(
            sys.executable, "-m", "swarm_client.cli", "--home", str(self.home),
            "connect", "--backend", self.origin, "--project", "swarm", "--workspace", str(workspace),
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env={**self.environment, "CODEX_THREAD_ID": str(uuid.uuid4()),
                 "T3CODE_THREAD_ID": thread_id, "T3CODE_CLI_PATH": str(executable)})
        output, error = await process.communicate()
        self.assertFalse(error, error.decode())
        attachment = json.loads(output)
        self.assertTrue(attachment["delivery"]["ready"], attachment)
        self.assertFalse(attachment["mcp"]["ready"])
        session = attachment["session"]["registration"]
        self.assertEqual(session["harness"], "t3")
        session_id = session["sessionId"]

        wrong = await self.call("connect", name="wrong", project="swarm", harness="t3", control=True,
            mode="solo", workspace=str(workspace / "wrong"), harness_session_id=thread_id, t3_cli=str(executable))
        self.assertEqual(wrong["error"], "t3_workspace_mismatch")
        server_config = attachment["mcp"]["server_config"]
        params = StdioServerParameters(**server_config, env={**self.environment, "T3CODE_THREAD_ID": thread_id})
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as client:
                await client.initialize()
                result = await client.call_tool("swarm_status")
                self.assertEqual(json.loads(result.content[0].text)["session"]["sessionId"], session_id)
        await self.eventually(lambda data: data["backends"][0]["sessions"][0]["mcp"]["ready"])

        status, _ = await self.submit_harness_prompt(session_id, "prompt", sender="another-user")
        self.assertEqual(status, 400)
        _, unsupported = await self.submit_harness_prompt(session_id, "prompt", delivery="inject")
        self.assertEqual(unsupported["error"], "unsupported_delivery_use_queue")
        _, unsupported = await self.submit_harness_prompt(session_id, "prompt", model="not-available")
        self.assertEqual(unsupported["error"], "unsupported_model_or_reasoning")
        for prompt, expected in (("T3 prompt", "completed"), ("lost result", "unknown"), ("needs approval", "unknown")):
            _, queued = await self.submit_harness_prompt(session_id, prompt)
            self.assertEqual(queued["status"], "queued")
            event = await self.terminal_event(queued["requestId"])
            self.assertEqual(event["status"], expected)
            if expected == "completed":
                self.assertIn("T3 final answer", event["output"])
        self.assertEqual(len(state.with_suffix(".sent").read_text().splitlines()), 3)

        # The picker metadata carries the thread's model, and reconnecting keeps the session ID.
        self.assertEqual(session["model"], "claude-opus-5-5")
        again = await self.call("connect", name="Swarm-t3", project="swarm", harness="t3", control=True,
            mode="solo", workspace=str(workspace), harness_session_id=thread_id, t3_cli=str(executable))
        self.assertEqual(again["session"]["registration"]["sessionId"], session_id)
        remote = await self.call("sessions")
        self.assertEqual([(s["sessionId"], s["model"]) for s in remote["payload"]], [(session_id, "claude-opus-5-5")])
        # Settling the T3 thread ends the conversation: it leaves the backend (and Discord pickers).
        state.write_text(json.dumps({"id": thread_id, "workspace": str(workspace), "settled": True}))
        await self.eventually(lambda data: not data["backends"][0]["sessions"])
        self.assertEqual((await self.call("sessions"))["payload"], [])
        status, gone = await self.submit_harness_prompt(session_id, "after settle")
        self.assertEqual((status, gone["error"]), (400, "session_unavailable_or_not_allowed"))

    async def spawn(self, sender="discord-test-owner", **request):
        default_channel = request.pop("default_channel", None)
        machine = request.pop("machine", None)
        async with self.http.post(self.origin + "/test/spawn/" + sender, json={
            "request": request, "machine": machine, "defaultChannelId": default_channel}) as response:
            return response.status, await response.json()

    async def test_spawn_starts_registers_and_defaults_new_t3_and_codex_conversations(self):
        await self.pair()
        root = Path(self.temp.name)
        executable = root / "t3"
        executable.write_text(f"#!{sys.executable}\n" + (Path(__file__).parent / "fixtures/t3_cli.py").read_text())
        executable.chmod(0o700)
        state = root / "t3_state.json"
        existing = "thread:existing:" + str(uuid.uuid4())
        state.write_text(json.dumps({"id": existing, "workspace": str(root)}))
        # Nothing tells the service where T3's CLI is (the tests drop T3CODE_*) until a T3 thread connects.
        connected = await self.call("connect", name="existing-t3", project="swarm", harness="t3", control=True,
            mode="solo", workspace=str(root), harness_session_id=existing, t3_cli=str(executable))
        self.assertEqual(connected["status"], "registered", connected)
        self.assertEqual(json.loads((self.home / "harnesses.json").read_text())["t3"]["cli"], str(executable))

        project = root / "proj"
        project.mkdir()
        status, spawned = await self.spawn(harness="t3", path=str(project), mode="solo", default_channel=777)
        self.assertEqual(status, 200, spawned)
        machine = json.loads((self.home / "config.json").read_text())["machine_name"]
        self.assertEqual((spawned["name"], spawned["harness"], spawned["machine"], spawned["projectId"]),
                         ("proj-t3", "t3", machine, "proj"))
        self.assertFalse(spawned["mcpReady"])
        self.assertEqual(spawned["mcpState"], "verify_in_thread")
        started = [json.loads(line) for line in state.with_suffix(".started").read_text().splitlines()]
        self.assertEqual(started[0]["workspace"], str(project))
        self.assertEqual(started[0]["args"], ["--json", "--title", "proj-t3"])
        self.assertIn("swarm_status", started[0]["message"])  # T3 needs a first message: the neutral opener.
        thread = next(iter(json.loads(state.read_text())["spawned"]))
        local = await self.call("status")
        attachment = next(x for x in local["backends"][0]["sessions"]
                          if x["registration"]["sessionId"] == spawned["sessionId"])
        self.assertEqual(attachment["harness_session_id"], thread)
        self.assertEqual(spawned["sessionId"], stable_session_id(
            json.loads((self.home / "config.json").read_text())["machine_id"], "discord-test-owner",
            self.origin, "t3", thread))
        async with self.http.get(self.origin + "/test/worker/discord-test-owner/777") as response:
            self.assertEqual(await response.json(), spawned["sessionId"])
        # The first prompt takes the /agent path to the new thread and its result comes back.
        _, queued = await self.submit_harness_prompt(spawned["sessionId"], "first spawned prompt")
        self.assertEqual(queued["status"], "queued", queued)
        event = await self.terminal_event(queued["requestId"])
        self.assertEqual(event["status"], "completed", event)
        self.assertIn("T3 final answer", event["output"])
        # The spawned thread verifies MCP once its stdio server reaches the connector.
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client
        params = StdioServerParameters(**attachment["mcp"]["server_config"],
                                       env={**self.environment, "T3CODE_THREAD_ID": thread})
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as client:
                await client.initialize()
                result = await client.call_tool("swarm_status")
                self.assertEqual(json.loads(result.content[0].text)["session"]["sessionId"], spawned["sessionId"])

        # Model and effort go to T3 with the provider the model implies.
        status, opus = await self.spawn(harness="t3", path=str(project), mode="swarm", name="Opus agent",
                                        model="claude-opus-5-5", reasoning="high")
        self.assertEqual(status, 200, opus)
        self.assertEqual((opus["name"], opus["mode"], opus["model"]), ("Opus agent", "swarm", "claude-opus-5-5"))
        args = json.loads(state.with_suffix(".started").read_text().splitlines()[-1])["args"]
        self.assertEqual(args, ["--json", "--title", "Opus agent", "--provider", "claudeAgent",
                                "--model", "claude-opus-5-5", "--option", "effort=high"])

        # Owner only: other members have no machine to spawn on, and cannot name this one.
        machine_id = json.loads((self.home / "config.json").read_text())["machine_id"]
        for sender in ("other-user", "outsider"):
            status, refused = await self.spawn(sender, harness="t3", path=str(project), mode="swarm", machine=machine_id)
            self.assertEqual((status, refused["error"]), (400, "machine_not_found"))
        # Path validation happens on the machine; T3's own refusal keeps its message.
        (root / "file.txt").write_text("x")
        outside = root / "outside"
        outside.mkdir()
        for path, error in ((str(root / "missing"), "spawn_path_not_found"),
                            (str(root / "file.txt"), "spawn_path_not_a_directory"),
                            ("relative/proj", "spawn_path_must_be_absolute")):
            status, refused = await self.spawn(harness="t3", path=path)
            self.assertEqual((status, refused["error"], refused["started"]), (400, error, False))
        status, refused = await self.spawn(harness="t3", path=str(outside))
        self.assertEqual(status, 400)
        self.assertTrue(refused["error"].startswith("t3_path_not_in_a_t3_project: No T3 Code project matches"), refused)
        self.assertEqual(len(json.loads(state.read_text())["spawned"]), 2)

        # Codex: a new daemon thread with the chosen model and effort, MCP verified like connect.
        async with self.http.get(self.origin + "/test/spawn-models/discord-test-owner/codex") as response:
            self.assertEqual(await response.json(), ["test-model"])
        status, refused = await self.spawn(harness="codex", path=str(project), model="not-a-model")
        self.assertEqual((status, refused["error"]), (400, "unsupported_model_or_reasoning"))
        status, codex = await self.spawn(harness="codex", path=str(project), model="test-model", reasoning="high")
        self.assertEqual(status, 200, codex)
        self.assertEqual((codex["name"], codex["harness"], codex["model"]), ("proj-codex", "codex", "test-model"))
        self.assertTrue(codex["mcpReady"], codex)
        calls = [json.loads(line) for line in (root / "calls.jsonl").read_text().splitlines()]
        starts = [c for c in calls if c["method"] == "thread/start"]
        self.assertEqual([c["params"] for c in starts], [{"cwd": str(project), "model": "test-model"}])
        self.assertIn({"threadId": next(c["params"]["threadId"] for c in calls if c["method"] == "thread/name/set"),
                       "effort": "high"}, [c["params"] for c in calls if c["method"] == "thread/settings/update"])
        self.assertIn("proj-codex", [c["params"]["name"] for c in calls if c["method"] == "thread/name/set"])
        _, queued = await self.submit_harness_prompt(codex["sessionId"], "codex first prompt")
        event = await self.terminal_event(queued["requestId"])
        self.assertEqual(event["status"], "completed", event)
        self.assertIn("codex first prompt", event["output"])
        remote = await self.call("sessions")
        self.assertEqual(len(remote["payload"]), 4)
        self.assertNotIn(str(project), json.dumps(remote))  # Paths stay on the machine.

    async def test_connector_restart_keeps_the_conversation_session_id(self):
        await self.pair()
        connect = dict(name="agent", project="swarm", harness="codex", mode="solo",
                       workspace="/project/0", harness_session_id="thread-restart")
        before = (await self.call("connect", **connect))["session"]["registration"]["sessionId"]
        await self.eventually(lambda s: s["backends"][0]["sessions"][0]["state"] == "registered")
        self.service.terminate()
        await self.service.wait()
        self.assertNotIn("Traceback", (await self.service.stderr.read()).decode())
        await self.start_service()
        after = (await self.call("connect", **connect))["session"]["registration"]["sessionId"]
        self.assertEqual(after, before)
        await self.eventually(lambda s: s["backends"][0]["sessions"][0]["state"] == "registered")
        remote = await self.call("sessions")
        self.assertEqual([s["sessionId"] for s in remote["payload"]], [before])

    async def connect_t3(self, threads=None):
        workspace = Path(self.temp.name)
        thread_id = "thread:project:" + str(uuid.uuid4())
        executable = workspace / "t3"
        fixture = (Path(__file__).parent / "fixtures/t3_cli.py").read_text()
        executable.write_text(f"#!{sys.executable}\n" + fixture)
        executable.chmod(0o700)
        state = workspace / "t3_state.json"
        state.write_text(json.dumps({"id": thread_id, "workspace": str(workspace),
                                     "threads": (threads or (lambda parent: {}))(thread_id)}))
        process = await asyncio.create_subprocess_exec(
            sys.executable, "-m", "swarm_client.cli", "--home", str(self.home),
            "connect", "--backend", self.origin, "--project", "swarm", "--workspace", str(workspace),
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env={**self.environment, "T3CODE_THREAD_ID": thread_id, "T3CODE_CLI_PATH": str(executable)})
        output, error = await process.communicate()
        self.assertFalse(error, error.decode())
        attachment = json.loads(output)
        self.assertEqual(attachment["session"]["registration"]["harness"], "t3")
        return thread_id, attachment, state

    async def mcp_tool(self, command, env, tool):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        environment = {key: value for key, value in self.environment.items() if key != "T3CODE_THREAD_ID"}
        params = StdioServerParameters(command=command[0], args=command[1:], env={**environment, **env})
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as client:
                await client.initialize()
                result = await client.call_tool(tool)
                return result.isError, result.content[0].text

    async def test_t3_subagent_threads_act_as_their_connected_parent(self):
        await self.pair()
        deep = ["deep-" + str(i) for i in range(5)]
        thread_id, attachment, state = await self.connect_t3(lambda parent: {
            # A delegate that already settled still belongs to the live parent.
            "child": {"parent": parent, "relationship": "subagent", "settled": True},
            "grandchild": {"parent": "child", "relationship": "subagent"},
            "handoff": {"parent": parent, "relationship": None},
            **{name: {"parent": deep[i - 1] if i else parent, "relationship": "subagent"}
               for i, name in enumerate(deep)},
        })
        self.assertEqual(attachment["mcp"]["server_name"], "swarm-t3")
        session_id = attachment["session"]["registration"]["sessionId"]
        config = attachment["mcp"]["server_config"]
        command = [config["command"], *config["args"]]

        for child in ("child", "grandchild"):
            failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": child}, "swarm_status")
            self.assertFalse(failed, text)
            status = json.loads(text)
            self.assertEqual(status["session"]["sessionId"], session_id)
            self.assertEqual(status["via_subagent_thread"], child)
        failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": "grandchild"}, "swarm_disconnect")
        self.assertTrue(failed)
        self.assertIn("disconnect_from_subagent_not_allowed", text)
        # A subagent's status call must not mark the parent's own MCP as verified.
        self.assertFalse((await self.call("status"))["backends"][0]["sessions"][0]["mcp"]["ready"])
        # Liveness (every 0.3 s here) inspects only the parent's own thread, so a settled
        # subagent never unregisters it, and the subagent keeps the parent's stable ID.
        await asyncio.sleep(1.5)
        sessions = (await self.call("status"))["backends"][0]["sessions"]
        self.assertEqual([s["registration"]["sessionId"] for s in sessions], [session_id])
        self.assertEqual((await self.call("sessions"))["payload"][0]["sessionId"], session_id)
        failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": "child"}, "swarm_status")
        self.assertFalse(failed, text)
        self.assertEqual(json.loads(text)["session"]["sessionId"], session_id)

        # Only subagent links count, and the walk stops after four levels.
        for unrelated in ("handoff", deep[-1], "unknown-thread"):
            failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": unrelated}, "swarm_status")
            self.assertTrue(failed)
            self.assertIn("mcp_session_missing_or_ambiguous", text)
        failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": deep[3]}, "swarm_status")
        self.assertFalse(failed, text)

        # Parent links are cached, but registration is checked live on every call.
        shown = state.with_suffix(".shown").read_text().splitlines().count("child")
        failed, _ = await self.mcp_tool(command, {"T3CODE_THREAD_ID": "child"}, "swarm_status")
        self.assertFalse(failed)
        self.assertEqual(state.with_suffix(".shown").read_text().splitlines().count("child"), shown)
        self.assertEqual((await self.call("disconnect", session_id=session_id))["status"], "disconnected")
        failed, text = await self.mcp_tool(command, {"T3CODE_THREAD_ID": "child"}, "swarm_status")
        self.assertTrue(failed)
        self.assertIn("mcp_session_missing_or_ambiguous", text)

    async def test_t3_thread_identity_takes_precedence_in_every_automatic_mcp_mode(self):
        from swarm_client.mcp_setup import server_command

        await self.pair()
        thread_id, attachment, _ = await self.connect_t3()
        session_id = attachment["session"]["registration"]["sessionId"]
        # A T3 thread switched to Codex reaches Swarm through the Codex config entry (--auto),
        # which also sees a native Codex ID. The T3 thread ID wins.
        codex = server_command(self.home, "codex")
        failed, text = await self.mcp_tool(codex, {"T3CODE_THREAD_ID": thread_id,
                                                   "CODEX_THREAD_ID": str(uuid.uuid4())}, "swarm_status")
        self.assertFalse(failed, text)
        self.assertEqual(json.loads(text)["session"]["sessionId"], session_id)
        claude = server_command(self.home, "claude")
        failed, text = await self.mcp_tool(claude, {"T3CODE_THREAD_ID": thread_id,
                                                    "CLAUDE_CODE_SESSION_ID": str(uuid.uuid4())}, "swarm_status")
        self.assertFalse(failed, text)
        self.assertEqual(json.loads(text)["session"]["sessionId"], session_id)

        # T3 can drop the ID for its own stdio servers on Codex: stay up and fail per call.
        t3 = server_command(self.home, "t3")
        failed, text = await self.mcp_tool(t3, {}, "swarm_status")
        self.assertTrue(failed)
        self.assertIn("t3_thread_identity_missing", text)

    async def test_claude_channel_round_trip_claims_one_exact_live_conversation(self):
        await self.pair()
        thread_id = str(uuid.uuid4())
        workspace = self.temp.name
        connect = await asyncio.create_subprocess_exec(
            sys.executable, "-m", "swarm_client.cli", "--home", str(self.home),
            "connect", "--backend", self.origin, "--project", "swarm", "--workspace", workspace, "--mode", "swarm",
            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env={**self.environment, "CLAUDE_CODE_SESSION_ID": thread_id})
        output, error = await connect.communicate()
        self.assertFalse(error, error.decode())
        attachment = json.loads(output)
        self.assertEqual(connect.returncode, 1, attachment)
        self.assertEqual(attachment["status"], "registered")
        self.assertEqual(attachment["delivery"]["state"], "verify_channel")
        session_id = attachment["session"]["registration"]["sessionId"]
        self.assertFalse(attachment["mcp"]["ready"])
        self.assertFalse(attachment["session"]["registration"]["control"])
        command = shlex.split(attachment["mcp"]["resume_command"])
        config = json.loads(command[command.index("--mcp-config") + 1])["mcpServers"]["swarm"]
        guard = config["env"]["SWARM_CLAUDE_HOOK_ID"]
        await self.eventually(lambda data: data["backends"][0]["sessions"][0]["state"] == "registered")
        status, _ = await self.submit_harness_prompt(session_id, "before proof", sender="another-user")
        self.assertEqual(status, 400)

        def hook(event, native_id=thread_id):
            session_hook(self.home, guard, {"hook_event_name": event, "session_id": native_id, "cwd": workspace})
        hook("SessionStart")
        process = await asyncio.create_subprocess_exec(
            config["command"], *config["args"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, env={**self.environment, **config["env"], "CLAUDE_CODE_SESSION_ID": thread_id})
        self.addAsyncCleanup(self.close_mcp_process, process)

        async def send(payload):
            process.stdin.write((json.dumps({"jsonrpc": "2.0", **payload}) + "\n").encode())
            await process.stdin.drain()

        async def receive(predicate):
            async with asyncio.timeout(8):
                while line := await process.stdout.readline():
                    message = json.loads(line)
                    if predicate(message):
                        return message
                self.fail("Claude MCP stream closed")

        async def tool(serial, name, arguments=None):
            await send({"id": serial, "method": "tools/call",
                        "params": {"name": name, "arguments": arguments or {}}})
            return (await receive(lambda msg: msg.get("id") == serial))["result"]

        await send({"id": 0, "method": "initialize", "params": {"protocolVersion": "2025-03-26",
                    "capabilities": {}, "clientInfo": {"name": "claude-fixture", "version": "1"}}})
        initialized = await receive(lambda msg: msg.get("id") == 0)
        self.assertIn("claude/channel", initialized["result"]["capabilities"]["experimental"])
        await send({"method": "notifications/initialized"})
        status = await tool(1, "swarm_status")
        self.assertEqual(json.loads(status["content"][0]["text"])["session"]["sessionId"], session_id)
        probe = await receive(lambda msg: msg.get("method") == "notifications/claude/channel")
        wrong = await tool(2, "swarm_channel_reply", {"request_id": str(uuid.uuid4()), "output": ""})
        self.assertTrue(wrong["isError"])
        reply = await tool(3, "swarm_channel_reply",
                           {"request_id": probe["params"]["meta"]["request_id"], "output": ""})
        self.assertFalse(reply["isError"])
        _, queued = await self.submit_harness_prompt(session_id, "Claude prompt", sender="another-user")
        self.assertEqual(queued["status"], "queued")
        notification = await receive(lambda msg: msg.get("method") == "notifications/claude/channel")
        self.assertEqual(notification["params"]["meta"]["request_id"], queued["requestId"])
        answer = {"request_id": queued["requestId"], "output": "Claude final text"}
        self.assertFalse((await tool(4, "swarm_channel_reply", answer))["isError"])
        self.assertTrue((await tool(5, "swarm_channel_reply", answer))["isError"])
        self.assertIn("Claude final text", (await self.terminal_event(queued["requestId"]))["output"])

        # A retained MCP process has the old env ID after /clear. The hook
        # records the new actual identity, so that process loses old access.
        hook("SessionEnd")
        hook("SessionStart", str(uuid.uuid4()))
        stale = await tool(6, "swarm_status")
        self.assertTrue(stale["isError"])
        self.assertIn("claude_live_session_identity_unavailable", stale["content"][0]["text"])

    async def close_mcp_process(self, process):
        process.stdin.close()
        await asyncio.wait_for(process.wait(), 5)
        self.assertNotIn("Traceback", (await process.stderr.read()).decode())

    async def test_workspace_mcp_tools_use_the_attached_project_jira_and_documents_without_discord(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        await self.pair()
        thread_id = str(uuid.uuid4())
        connected = await self.call("connect", name="workspace-agent", project="swarm", harness="codex",
            mode="solo", workspace=self.temp.name, harness_session_id=thread_id, control=True)
        self.assertTrue(connected["mcp"]["ready"], connected)
        connection_before = (await self.call("sessions"))["payload"][0]["connectionId"]
        params = StdioServerParameters(command=sys.executable, args=["-m", "swarm_client.cli",
            "--home", str(self.home), "mcp", "--backend", self.origin,
            "--workspace", self.temp.name, "--harness-session-id", thread_id])
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as mcp:
                await mcp.initialize()

                async def tool(name, **arguments):
                    result = await mcp.call_tool(name, arguments)
                    self.assertFalse(result.isError, result)
                    return json.loads(result.content[0].text)

                tools = {item.name: item for item in (await mcp.list_tools()).tools}
                self.assertNotIn("initiative_delete", tools)
                self.assertNotIn("work_item_delete", tools)
                self.assertIn("document_delete", tools)
                update_schema = tools["work_item_update"].inputSchema
                self.assertNotIn("expected_version", update_schema["properties"])
                self.assertIn("key", update_schema["required"])
                self.assertIn("only after the user agrees", tools["work_item_update"].description)
                self.assertIn("only after the user agrees", tools["initiative_update"].description)
                self.assertIn("page_token", tools["work_item_list"].inputSchema["properties"])

                # Initiatives and work items are Jira issues (an in-memory fake in this backend fixture).
                epic = (await tool("initiative_create", summary="Agent workspace",
                                   description_markdown="Big **goal**"))["item"]
                self.assertRegex(epic["key"], r"^SWARM-\d+$")
                self.assertEqual((epic["type"], epic["status"]), ("Epic", "To Do"))
                self.assertTrue(epic["url"].endswith("/browse/" + epic["key"]))
                feature = (await tool("work_item_create", summary="Search features", type="Story",
                                      labels=["kind:feature", "size:s"], initiative_key=epic["key"]))["item"]
                issue = (await tool("work_item_create", summary="Fix filters", type="Bug",
                                    initiative_key=epic["key"]))["item"]
                task = (await tool("work_item_create", summary="Standalone chore"))["item"]
                self.assertEqual(task["type"], "Task")
                self.assertEqual(feature["labels"], ["kind:feature", "size:s"])
                self.assertEqual(feature["parent"]["key"], epic["key"])
                children = await tool("work_item_list", initiative_key=epic["key"], status="To Do", type="Story")
                self.assertEqual([item["key"] for item in children["items"]], [feature["key"]])
                self.assertEqual(children["items"][0]["parent"]["summary"], epic["summary"])
                page = await tool("work_item_list", limit=2)
                more = await tool("work_item_list", limit=2, page_token=page["nextPageToken"])
                self.assertEqual(len(page["items"]) + len(more["items"]), 3)
                self.assertIsNone(more["nextPageToken"])
                self.assertEqual(len((await tool("initiative_list", query="workspace"))["items"]), 1)
                epic = (await tool("initiative_update", key=epic["key"], description_markdown="Updated scope"))["item"]
                self.assertEqual((await tool("initiative_get", key=epic["key"]))["item"]["descriptionMarkdown"],
                                 "Updated scope")
                invalid = await mcp.call_tool("work_item_create", {"summary": "Bad", "type": "Feature"})
                self.assertTrue(invalid.isError)
                self.assertIn("invalid_issue_type", invalid.content[0].text)
                self.assertIn("Task, Bug, Story", invalid.content[0].text)
                numeric = await mcp.call_tool("work_item_get", {"key": "12"})
                self.assertTrue(numeric.isError)
                wrong_status = await mcp.call_tool("work_item_update", {"key": feature["key"], "status": "verification"})
                self.assertTrue(wrong_status.isError)
                self.assertIn("In Review", wrong_status.content[0].text)
                feature = (await tool("work_item_update", key=feature["key"], status="In Review"))["item"]
                self.assertEqual((await tool("work_item_get", key=feature["key"]))["item"]["status"], "In Review")
                unlinked = (await tool("work_item_update", key=issue["key"], clear_initiative=True))["item"]
                self.assertIsNone(unlinked["parent"])

                # Each issue has one Discord thread: a post in the project's #jira forum (a fake Discord here).
                self.assertTrue(tools["work_item_thread"].annotations.idempotentHint)
                self.assertEqual(set(tools["work_item_thread"].inputSchema["properties"]), {"key"})
                thread = await tool("work_item_thread", key=feature["key"])
                self.assertFalse(thread["thread"]["created"])
                self.assertTrue(thread["thread"]["forumPost"])
                self.assertTrue(thread["thread"]["url"].startswith("https://discord.com/channels/1/"))
                self.assertEqual(thread["item"]["key"], feature["key"])
                again = await tool("work_item_thread", key=feature["key"])
                self.assertFalse(again["thread"]["created"])
                self.assertEqual(again["thread"]["threadId"], thread["thread"]["threadId"])
                self.assertFalse((await tool("initiative_thread", key=epic["key"]))["thread"]["created"])
                wrong_kind = await mcp.call_tool("work_item_thread", {"key": epic["key"]})
                self.assertTrue(wrong_kind.isError)
                self.assertIn("is_an_initiative", wrong_kind.content[0].text)

                document = (await tool("document_create", title="API design", markdown="# Initial"))["item"]
                document = (await tool("document_update", id=document["id"], expected_version=1,
                                       markdown="# Revised 🌍"))["item"]
                self.assertEqual((await tool("document_get", id=document["id"]))["item"]["markdown"], "# Revised 🌍")
                self.assertEqual((await tool("document_list", query="API"))["total"], 1)
                stale = await mcp.call_tool("document_update", {"id": document["id"], "expected_version": 1,
                                                              "markdown": "Overwrite"})
                self.assertTrue(stale.isError)
                self.assertIn("version_conflict_read_again", stale.content[0].text)
                await tool("document_delete", id=document["id"], expected_version=document["version"])
                self.assertEqual((await tool("document_list"))["total"], 0)
        connection_after = (await self.call("sessions"))["payload"][0]["connectionId"]
        self.assertEqual(connection_before, connection_after)
        async with self.http.get(self.origin + "/test/chat-sent") as response:
            self.assertEqual(await response.json(), [])

    async def test_stdio_mcp_reads_replies_and_reacts_over_the_registered_socket(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client

        await self.pair()
        thread_id = str(uuid.uuid4())
        connected = await self.call("connect", name="chat-agent", project="swarm", harness="codex",
            mode="solo", workspace=self.temp.name, harness_session_id=thread_id, control=True)
        session_id = connected["session"]["registration"]["sessionId"]
        await self.eventually(lambda s: s["backends"][0]["sessions"][0]["state"] == "registered")
        original_connection = (await self.call("sessions"))["payload"][0]["connectionId"]
        params = StdioServerParameters(command=sys.executable, args=["-m", "swarm_client.cli",
            "--home", str(self.home), "mcp", "--backend", self.origin,
            "--workspace", self.temp.name, "--harness-session-id", thread_id])
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as mcp:
                await mcp.initialize()
                tools = {tool.name: tool for tool in (await mcp.list_tools()).tools}
                react = "discord_react_to_message"
                self.assertEqual(set(tools), {"swarm_status", "swarm_disconnect", "discord_get_channel",
                    "discord_read_messages", "discord_send_message", "discord_list_emojis", "discord_ask_question", react}
                    | AGENT_TOOLS | WORKSPACE_TOOLS)
                self.assertTrue(tools[react].annotations.idempotentHint)
                self.assertTrue(tools["swarm_disconnect"].annotations.destructiveHint)
                self.assertFalse(tools["swarm_disconnect"].annotations.readOnlyHint)

                async def tool(name, **arguments):
                    result = await mcp.call_tool(name, arguments)
                    self.assertFalse(result.isError, result)
                    return json.loads(result.content[0].text)

                channel = await tool("discord_get_channel", channel_id="456")
                self.assertTrue(channel["isThread"])
                reading = asyncio.create_task(tool("discord_read_messages", channel_id="456", limit=2))
                # Agent acknowledgments and CLI calls still flow during a pending Discord read.
                async with self.http.post(self.origin + "/test/agent/discord-test-owner", json={
                    "sessionId": session_id, "prompt": "Keep working in the harness"}) as response:
                    self.assertEqual((await response.json())["status"], "queued")
                page = await reading
                self.assertEqual([m["id"] for m in page["messages"]], ["4", "5"])
                self.assertIn("🌍", page["messages"][0]["content"])
                self.assertEqual(page["messages"][1]["replyToMessageId"], "4")
                self.assertEqual(page["messages"][1]["footer"], "Agent: test sender")
                self.assertEqual(page["nextAfterMessageId"], "5")
                older = await tool("discord_read_messages", channel_id="456", limit=2,
                    before_message_id=page["nextBeforeMessageId"])
                self.assertEqual([m["id"] for m in older["messages"]], ["2", "3"])
                newer = await tool("discord_read_messages", channel_id="456", limit=1,
                    after_message_id=older["nextAfterMessageId"])
                self.assertEqual([m["id"] for m in newer["messages"]], ["4"])
                replies = await tool("discord_read_messages", channel_id="456", after_message_id="4")
                self.assertEqual([m["id"] for m in replies["messages"]], ["5"])
                caught_up = await tool("discord_read_messages", channel_id="456", after_message_id="5")
                self.assertEqual(caught_up["messages"], [])
                self.assertEqual(caught_up["nextAfterMessageId"], "5")
                for arguments, reason in [
                    ({"before_message_id": "4", "after_message_id": "3"}, "mutually exclusive"),
                    ({"after_message_id": "0"}, "validation error"),
                    ({"after_message_id": "18446744073709551616"}, "invalid_discord_id"),
                ]:
                    invalid_cursor = await mcp.call_tool("discord_read_messages", {"channel_id": "456", **arguments})
                    self.assertTrue(invalid_cursor.isError)
                    self.assertIn(reason, invalid_cursor.content[0].text)
                sent = await tool("discord_send_message", channel_id="456", content="Tests passed 🌍",
                    reply_to_message_id="5")
                self.assertEqual(sent["url"], "https://discord.com/channels/1/456/900")
                catalog = await tool("discord_list_emojis", channel_id="456", query="WAV")
                emoji = catalog["emojis"][0]
                self.assertEqual(catalog["guildId"], "1")
                self.assertEqual(emoji["name"], "wave")
                self.assertEqual(emoji["messageText"], "<a:wave:123456789>")
                await tool("discord_send_message", channel_id="123", content=emoji["messageText"])
                target = {"channel_id": "456", "message_id": "5"}
                default_reaction = await tool(react, **target)
                self.assertEqual(default_reaction,
                    {"status": "ok", "channelId": "456", "messageId": "5", "emoji": "👍"})
                self.assertEqual(await tool(react, emoji="👍", **target), default_reaction)
                self.assertEqual((await tool(react, emoji="👩🏽‍💻", **target))["emoji"], "👩🏽‍💻")
                self.assertEqual((await tool(react, emoji=emoji["reactionEmoji"], **target))["emoji"], "wave:123456789")
                updated = await tool("discord_read_messages", channel_id="456", limit=1)
                self.assertCountEqual(updated["messages"][0]["reactions"],
                    [{"emoji": emoji, "count": 1, "botReacted": True}
                     for emoji in ("👍", "👩🏽‍💻", "wave:123456789")])
                for args, code in [
                    ({**target, "emoji": "not an emoji"}, "invalid_emoji"),
                    ({**target, "message_id": "999"}, "discord_message_not_found"),
                    ({**target, "channel_id": "789"}, "discord_access_denied"),
                ]:
                    error = await mcp.call_tool(react, args)
                    self.assertTrue(error.isError)
                    self.assertIn(code, error.content[0].text)
                denied = await mcp.call_tool("discord_read_messages", {"channel_id": "789"})
                self.assertTrue(denied.isError)
                self.assertIn("discord_access_denied", denied.content[0].text)
                denied_catalog = await mcp.call_tool("discord_list_emojis", {"channel_id": "789"})
                self.assertTrue(denied_catalog.isError)
                self.assertIn("discord_access_denied", denied_catalog.content[0].text)
                invalid = await mcp.call_tool("discord_send_message", {"channel_id": "123", "content": "x" * 1801})
                self.assertTrue(invalid.isError)
                await self.call("disconnect", session_id=session_id)
                offline = await mcp.call_tool("discord_send_message", {"channel_id": "123", "content": "too late"})
                self.assertTrue(offline.isError)
                self.assertTrue((await mcp.call_tool(react, target)).isError)
        async with self.http.get(self.origin + "/test/chat-sent") as response:
            sent_messages = await response.json()
        self.assertEqual(len(sent_messages), 2)
        self.assertEqual(sent_messages[0]["replyTo"], "5")
        self.assertEqual(sent_messages[0]["attribution"]["sessionId"], session_id)
        self.assertEqual(sent_messages[0]["attribution"]["agentName"], "chat-agent")
        self.assertEqual(sent_messages[0]["attribution"]["ownerId"], "discord-test-owner")
        self.assertEqual(sent_messages[0]["content"], "Tests passed 🌍")
        self.assertEqual(sent_messages[1]["content"], "<a:wave:123456789>")
        async with self.http.get(self.origin + "/diagnostics") as response:
            connections = (await response.json())["activeConnections"]
        self.assertEqual([c["id"] for c in connections], [original_connection])

    async def test_stdio_mcp_images_are_opt_in_and_bounded(self):
        from mcp import ClientSession, StdioServerParameters
        from mcp.client.stdio import stdio_client
        from mcp.types import ImageContent

        await self.pair()
        connected = await self.call("connect", name="vision-agent", project="swarm", harness="codex",
            mode="solo", workspace=self.temp.name, control=False)
        session_id = connected["session"]["registration"]["sessionId"]
        downloads = Path(self.temp.name) / "cdn-calls"
        fixture = ROOT / "Client/tests/fixtures/mcp_discord_cdn.py"
        params = StdioServerParameters(command=sys.executable, args=[str(fixture), str(downloads),
            "--home", str(self.home), "mcp", "--backend", self.origin, "--session", session_id])
        async with stdio_client(params) as (reader, writer):
            async with ClientSession(reader, writer) as mcp:
                await mcp.initialize()
                arguments = {"channel_id": "456", "limit": 2}
                plain = await mcp.call_tool("discord_read_messages", arguments)
                self.assertFalse(plain.isError, plain.content[0].text)
                self.assertEqual(plain.structuredContent["imageResults"], [])
                self.assertEqual(len(plain.content), 1)
                self.assertFalse(downloads.exists())

                with_images = await mcp.call_tool("discord_read_messages", {**arguments, "include_images": True})
                self.assertFalse(with_images.isError, with_images.content[0].text)
                page = with_images.structuredContent
                self.assertEqual(json.loads(with_images.content[0].text), page)
                self.assertEqual(page["messages"], plain.structuredContent["messages"])
                self.assertEqual(len(with_images.content), 4)
                for image, (mime_type, data) in zip(with_images.content[1:], [
                    ("image/jpeg", "/9j/"), ("image/webp", "UklGRgAAAABXRUJQ"), ("image/png", "iVBORw0KGgo="),
                ], strict=True):
                    self.assertIsInstance(image, ImageContent)
                    self.assertEqual((image.mimeType, image.data), (mime_type, data))
                results = {item["name"]: item for item in page["imageResults"]}
                self.assertEqual([(item["messageId"], item["name"], item["imageIndex"])
                                  for item in results.values() if item["status"] == "included"], [
                    ("5", "first.jpg", 0), ("4", "second.webp", 1), ("4", "third.png", 2),
                ])
                for name, status, reason in [
                    ("large.png", "skipped", "too_large"),
                    ("stream-large.png", "skipped", "too_large"),
                    ("old-link.png", "unavailable", "download_failed"),
                    ("redirect.png", "unavailable", "download_failed"),
                    ("over-count.png", "skipped", "over_budget"),
                    ("notes.txt", "skipped", "unsupported_type"),
                    ("outside.png", "unavailable", "invalid_cdn_url"),
                ]:
                    self.assertEqual((results[name]["status"], results[name]["reason"]), (status, reason))
                self.assertEqual(downloads.read_text().splitlines(), [
                    "stream-large.png", "old-link.png", "redirect.png", "first.jpg", "second.webp", "third.png",
                ])

                budget = await mcp.call_tool("discord_read_messages", {
                    "channel_id": "456", "limit": 1, "before_message_id": "4", "include_images": True,
                })
                self.assertFalse(budget.isError, budget.content[0].text)
                self.assertEqual([(item["name"], item["status"], item.get("reason"))
                                  for item in budget.structuredContent["imageResults"]], [
                    ("full.png", "included", None), ("almost-full.png", "included", None),
                    ("over-total.png", "skipped", "over_budget"), ("fits-remaining.gif", "included", None),
                ])
                self.assertEqual(len(budget.content), 4)
                self.assertEqual(budget.content[3].mimeType, "image/gif")

    async def test_cli_saves_project_preferences_without_credentials(self):
        await self.pair()
        workspace = Path(self.temp.name) / "project"
        workspace.mkdir()

        async def cli(*arguments):
            process = await asyncio.create_subprocess_exec(
                sys.executable, "-m", "swarm_client.cli", "--home", str(self.home), *arguments,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=self.environment)
            output, error = await process.communicate()
            self.assertEqual(process.returncode, 0, error.decode() + output.decode())
            return json.loads(output)

        result = await cli("connect", "--workspace", str(workspace), "--backend", self.origin,
                           "--project", "swarm", "--harness", "codex", "--name", "my-agent",
                           "--harness-session-id", "live-thread", "--registration-only")
        self.assertEqual(result["status"], "registered")
        saved = json.loads((workspace / ".swarm/config.json").read_text())
        self.assertEqual(saved["backend"], self.origin)
        self.assertEqual(saved["project_id"], "swarm")
        self.assertNotIn("token", json.dumps(saved))
        again = await cli("connect", "--workspace", str(workspace), "--harness", "codex",
                          "--harness-session-id", "live-thread", "--registration-only")
        self.assertEqual(again["session"]["registration"]["sessionId"], result["session"]["registration"]["sessionId"])
        self.assertEqual(again["session"]["registration"]["name"], "my-agent")
        changed = await cli("connect", "--workspace", str(workspace), "--harness", "codex",
                            "--harness-session-id", "live-thread", "--registration-only", "--name", "renamed", "--mode", "swarm")
        self.assertEqual(changed["session"]["registration"]["name"], "renamed")
        self.assertEqual(changed["session"]["registration"]["mode"], "swarm")
        removed = await cli("disconnect", "--workspace", str(workspace), "--session",
                            result["session"]["registration"]["sessionId"])
        self.assertTrue(removed["removed"])

    async def test_connect_automatically_installs_mcp_and_routes_each_calling_thread(self):
        await self.pair()
        sessions = []
        for index in range(2):
            native = str(uuid.uuid4())
            connected = await self.call("connect", name=f"auto-{index}", project="swarm", harness="codex",
                mode="solo", workspace=self.temp.name, harness_session_id=native, control=True)
            self.assertTrue(connected["mcp"]["ready"], connected)
            sessions.append((native, connected["session"]["registration"]["sessionId"]))
        self.assertEqual(self.daemon.mcp_config["unrelated"], {"command": "preserve-me"})
        calls = [json.loads(line) for line in (Path(self.temp.name) / "calls.jsonl").read_text().splitlines()]
        self.assertEqual(sum(c["method"] == "config/value/write" for c in calls), 1)
        self.assertTrue(any(c["method"] == "config/mcpServer/reload" for c in calls))
        for native, session_id in sessions:
            result = await self.daemon.mcp_request(native, "call", {"tool": "swarm_status", "_meta": {"threadId": native}})
            self.assertFalse(result.get("isError"), result)
            self.assertEqual(json.loads(result["content"][0]["text"])["session"]["sessionId"], session_id)
            result = await self.daemon.mcp_request(native, "call", {"tool": "discord_send_message",
                "arguments": {"channel_id": "123", "content": "My own update"}, "_meta": {"threadId": native}})
            self.assertFalse(result.get("isError"), result)
        missing = await self.daemon.mcp_request(sessions[0][0], "call", {"tool": "swarm_status"})
        self.assertTrue(missing["isError"])
        self.assertIn("mcp_thread_identity_missing", missing["content"][0]["text"])
        async with self.http.get(self.origin + "/test/chat-sent") as response:
            posts = await response.json()
        self.assertEqual([p["attribution"]["sessionId"] for p in posts], [s[1] for s in sessions])

    async def test_mcp_setup_failures_preserve_delivery_and_existing_config(self):
        await self.pair()
        self.daemon.mcp_config["swarm"] = {"command": "someone-elses-server"}
        conflict = await self.call("connect", name="conflict", project="swarm", harness="codex", mode="solo",
            workspace=self.temp.name, harness_session_id=str(uuid.uuid4()), control=True)
        self.assertEqual(conflict["status"], "registered")
        self.assertEqual(conflict["mcp"]["error"], "mcp_config_conflict")
        self.assertNotIn("registration_command", conflict["mcp"])
        self.assertEqual(self.daemon.mcp_config["swarm"], {"command": "someone-elses-server"})
        del self.daemon.mcp_config["swarm"]
        (Path(self.temp.name) / "no-mcp-reload").touch()
        unsupported = await self.call("connect", name="old-daemon", project="swarm", harness="codex", mode="solo",
            workspace=self.temp.name, harness_session_id=str(uuid.uuid4()), control=True)
        self.assertEqual(unsupported["status"], "registered")
        self.assertEqual(unsupported["mcp"]["error"], "mcp_live_reload_unavailable")
        self.assertFalse(unsupported["mcp"]["ready"])
        process = await asyncio.create_subprocess_exec(sys.executable, "-m", "swarm_client.cli",
            "--home", str(self.home), "connect", "--backend", self.origin, "--workspace", self.temp.name,
            "--project", "swarm", "--harness", "codex", "--harness-session-id", str(uuid.uuid4()),
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=self.environment)
        output, error = await process.communicate()
        self.assertFalse(error, error.decode())
        self.assertEqual(process.returncode, 1)
        mcp = json.loads(output)["mcp"]
        self.assertEqual(mcp["error"], "mcp_live_reload_unavailable")
        self.assertEqual(shlex.split(mcp["registration_command"]), [
            "codex", "mcp", "add", "swarm", "--", sys.executable, "-m", "swarm_client.cli",
            "--home", str(self.home.resolve()), "mcp", "--auto"])

    async def test_cli_consumed_discord_request_completes_with_original_prompt_context(self):
        await self.pair()
        (Path(self.temp.name) / "cli-start-race").touch()
        (Path(self.temp.name) / "history-only").touch()
        connected = await self.call("connect", name="queue-agent", project="swarm", harness="codex", mode="solo",
            workspace=self.temp.name, harness_session_id=str(uuid.uuid4()), control=True)
        session_id = connected["session"]["registration"]["sessionId"]
        prompt = "Explain the test failure 🌍"
        async with self.http.post(self.origin + "/test/agent/discord-test-owner", json={
                "sessionId": session_id, "prompt": prompt}) as response:
            accepted = await response.json()
        self.assertEqual(accepted["status"], "queued")
        for _ in range(100):
            async with self.http.get(self.origin + "/test/agent-events") as response:
                events = await response.json()
            matching = [e for e in events if e["update"]["requestId"] == accepted["requestId"]]
            if any(e["update"]["status"] == "completed" for e in matching):
                break
            await asyncio.sleep(.05)
        else:
            self.fail(str(events))
        self.assertFalse(any(e["update"]["status"] == "unknown" for e in matching))
        completed = next(e for e in matching if e["update"]["status"] == "completed")
        self.assertEqual(completed["destination"]["prompt"], prompt)
        self.assertIn(prompt, completed["update"]["output"])


if __name__ == "__main__":
    unittest.main()
