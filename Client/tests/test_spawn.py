"""/spawn on the connector: owner check, path validation and both harness adapters, with fakes."""
import asyncio
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest import mock
import uuid

from swarm_client.backend import BackendLink
from swarm_client.codex import CodexAdapter
from swarm_client.codex_rpc import CodexError
from swarm_client.harness import SPAWN_OPENER, HarnessError, StartedConversationError
from swarm_client.service import Connector
from swarm_client.t3 import T3Adapter, t3_provider


class Socket:
    closed = False

    def __init__(self):
        self.messages = []

    async def send_str(self, text):
        self.messages.append(json.loads(text))


def link_with(service, owner="owner"):
    link = BackendLink.__new__(BackendLink)
    link.origin, link.ws = "https://swarm.example", Socket()
    link.send_lock, link.handled = asyncio.Lock(), {}
    link.service = service
    service.storage = SimpleNamespace(credentials={link.origin: {"ownerId": owner}})
    return link


def envelope(kind="agent.spawn", **payload):
    request_id = str(uuid.uuid4())
    return {"version": 1, "id": request_id, "type": kind,
            "payload": {"requestId": request_id, "senderId": "owner", "harness": "t3", "path": "/p", **payload}}


class SpawnRequestTests(unittest.IsolatedAsyncioTestCase):
    async def test_only_the_paired_owner_can_spawn_whatever_the_mode(self):
        service = SimpleNamespace(spawn=mock.AsyncMock(), spawn_options=mock.AsyncMock())
        link = link_with(service)
        for mode in ("solo", "swarm"):
            for kind in ("agent.spawn", "agent.spawn.options"):
                message = envelope(kind, senderId="another-member", mode=mode)
                await link.spawn_request(link.ws, message)
                reply = link.ws.messages[-1]
                self.assertEqual((reply["type"], reply["id"]), ("agent.spawn.reply", message["id"]))
                self.assertEqual(reply["payload"], {"requestId": message["id"], "status": "failed",
                                                    "error": "spawn_owner_only"})
        service.spawn.assert_not_awaited()
        service.spawn_options.assert_not_awaited()

    async def test_duplicate_envelopes_start_one_conversation(self):
        calls = []

        async def spawn(link, payload):
            calls.append(payload)
            await asyncio.sleep(0.01)
            return {"status": "spawned", "sessionId": "s"}
        link = link_with(SimpleNamespace(spawn=spawn))
        message = envelope()
        await asyncio.gather(link.spawn_request(link.ws, message), link.spawn_request(link.ws, message))
        self.assertEqual(len(calls), 1)
        self.assertEqual(link.ws.messages[0], link.ws.messages[1])

    async def test_a_started_but_unconnected_conversation_is_reported_as_such(self):
        async def spawn(link, payload):
            raise StartedConversationError("spawn_registration_failed")
        link = link_with(SimpleNamespace(spawn=spawn))
        await link.spawn_request(link.ws, envelope())
        self.assertEqual(link.ws.messages[-1]["payload"]["started"], True)
        self.assertEqual(link.ws.messages[-1]["payload"]["error"], "spawn_registration_failed")


class ConnectorSpawnTests(unittest.IsolatedAsyncioTestCase):
    def connector(self, home):
        storage = SimpleNamespace(home=Path(home), credentials={}, config={"machine_id": "m"})
        return Connector(storage, None)

    async def test_invalid_harness_and_paths_are_refused_before_anything_starts(self):
        with tempfile.TemporaryDirectory() as directory:
            connector = self.connector(directory)
            connector.t3_adapter = mock.Mock(side_effect=AssertionError("no start"))
            connector.codex_adapter = mock.Mock(side_effect=AssertionError("no start"))
            file = Path(directory) / "file"
            file.write_text("x")
            cases = [({"harness": "claude", "path": directory}, "claude_spawn_unsupported_start_claude_code_locally"),
                     ({"harness": "cursor", "path": directory}, "harness_spawn_unsupported"),
                     ({"harness": "t3", "path": "relative"}, "spawn_path_must_be_absolute"),
                     ({"harness": "t3", "path": directory + "/missing"}, "spawn_path_not_found"),
                     ({"harness": "codex", "path": str(file)}, "spawn_path_not_a_directory"),
                     ({"harness": "t3", "path": directory + "\n"}, "spawn_path_invalid"),
                     ({"harness": "t3", "path": directory, "mode": "team"}, "invalid_request"),
                     ({"harness": "t3", "path": directory, "name": "x" * 81}, "invalid_request")]
            for payload, code in cases:
                with self.assertRaisesRegex(HarnessError, "^" + code + "$"):
                    await connector.spawn(None, payload)

    def test_t3_cli_comes_from_the_last_attachment_then_the_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            connector = self.connector(directory)
            cli = Path(directory) / "t3"
            cli.write_text("")
            nowhere = mock.patch.multiple("swarm_client.service", shutil=mock.Mock(which=lambda _: None))
            with nowhere, mock.patch.dict(os.environ, {}, clear=True), \
                    mock.patch("pathlib.Path.home", return_value=Path(directory) / "home"):
                with self.assertRaisesRegex(HarnessError, "t3_cli_unknown_connect_a_t3_session_first"):
                    connector.t3_location()
                with mock.patch.dict(os.environ, {"T3CODE_CLI_PATH": "/env/t3", "T3CODE_HOME": "/env/home"}):
                    self.assertEqual(connector.t3_location(), ("/env/t3", "/env/home"))
                    # A successful T3 attachment is remembered across connector restarts.
                    connector.remember_harness("t3", {"cli": str(cli), "home": "/t3-home"})
                    self.assertEqual(self.connector(directory).t3_location(), (str(cli), "/t3-home"))
                    connector.remember_harness("codex", {"socket": "/custom.sock"})
                    self.assertEqual(connector.known_harness("t3")["cli"], str(cli))
                    self.assertEqual(connector.codex_adapter()[0], "/custom.sock")


class T3StartTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.cli = self.root / "t3"
        self.cli.write_text(f"#!{sys.executable}\n" + (Path(__file__).parent / "fixtures/t3_cli.py").read_text())
        self.cli.chmod(0o700)
        self.state = self.root / "t3_state.json"
        self.state.write_text(json.dumps({"id": "thread:existing", "workspace": str(self.root)}))

    async def asyncTearDown(self):
        self.temp.cleanup()

    def started(self):
        return [json.loads(line) for line in self.state.with_suffix(".started").read_text().splitlines()]

    async def test_start_passes_title_model_effort_and_opener(self):
        adapter = T3Adapter(str(self.cli), "/t3-home")
        thread = await adapter.start(str(self.root), "proj-t3", None, None, SPAWN_OPENER)
        self.assertTrue(thread.startswith("thread:spawned:"))
        first = self.started()[0]
        self.assertEqual(first["args"], ["--json", "--base-dir", "/t3-home", "--title", "proj-t3"])
        self.assertEqual(first["message"], SPAWN_OPENER)
        await adapter.start(str(self.root), "codex-in-t3", "gpt-5.5", "high", SPAWN_OPENER)
        self.assertEqual(self.started()[1]["args"][-6:], ["--provider", "codex", "--model", "gpt-5.5",
                                                          "--option", "reasoningEffort=high"])
        # The new thread is a normal attachable T3 thread in its project folder.
        await adapter.attach({"harness_session_id": thread, "workspace": str(self.root)})
        self.assertEqual((t3_provider("claude-sonnet-5-5"), t3_provider("Opus-5"), t3_provider("gpt-5.5")),
                         ("claudeAgent", "claudeAgent", "codex"))

    async def test_t3_errors_are_explicit(self):
        adapter = T3Adapter(str(self.cli), None)
        with self.assertRaisesRegex(HarnessError, "^t3_effort_requires_model$"):
            await adapter.start(str(self.root), "x", None, "high", SPAWN_OPENER)
        with self.assertRaisesRegex(HarnessError, "^t3_path_not_in_a_t3_project: No T3 Code project matches"):
            await adapter.start(str(self.root / "outside"), "x", None, None, SPAWN_OPENER)
        with self.assertRaisesRegex(HarnessError, "^t3_cli_unavailable$"):
            await T3Adapter(str(self.root / "missing-cli"), None).start(str(self.root), "x", None, None, "hi")


class FakeRpc:
    def __init__(self, fail=()):
        self.calls, self.fail = [], set(fail)

    async def connect(self):
        pass

    async def call(self, method, params, timeout=8):
        self.calls.append((method, params))
        if method in self.fail:
            raise CodexError("codex_rejected")
        if method == "model/list":
            return {"data": [{"model": "gpt-5.5", "displayName": "GPT-5.5",
                              "supportedReasoningEfforts": [{"reasoningEffort": "low"}, {"reasoningEffort": "high"}]}]}
        if method == "thread/start":
            return {"thread": {"id": "new-thread"}, "model": params.get("model", "gpt-5.5")}
        return {}


class CodexStartTests(unittest.IsolatedAsyncioTestCase):
    async def test_start_uses_thread_start_then_settings_and_name(self):
        rpc = FakeRpc()
        self.assertEqual(await CodexAdapter(rpc).start("/work", "work-codex", "gpt-5.5", "high"), "new-thread")
        methods = [(m, p) for m, p in rpc.calls if m != "model/list"]
        self.assertEqual(methods, [("thread/start", {"cwd": "/work", "model": "gpt-5.5"}),
                                   ("thread/settings/update", {"threadId": "new-thread", "effort": "high"}),
                                   ("thread/name/set", {"threadId": "new-thread", "name": "work-codex"})])

    async def test_unknown_model_or_effort_never_starts_a_thread(self):
        for model, effort in (("gpt-unknown", None), ("gpt-5.5", "ultra"), (None, "ultra")):
            rpc = FakeRpc()
            with self.assertRaisesRegex(HarnessError, "^unsupported_model_or_reasoning$"):
                await CodexAdapter(rpc).start("/work", "x", model, effort)
            self.assertNotIn("thread/start", [m for m, _ in rpc.calls])

    async def test_failures_after_the_thread_exists_say_so(self):
        with self.assertRaises(StartedConversationError):
            await CodexAdapter(FakeRpc(fail={"thread/settings/update"})).start("/work", "x", None, "high")
        # A refused name is cosmetic; a refused start is a plain failure.
        self.assertEqual(await CodexAdapter(FakeRpc(fail={"thread/name/set"})).start("/work", "x"), "new-thread")
        with self.assertRaisesRegex(HarnessError, "^codex_start_failed$"):
            await CodexAdapter(FakeRpc(fail={"thread/start"})).start("/work", "x")


if __name__ == "__main__":
    unittest.main()
