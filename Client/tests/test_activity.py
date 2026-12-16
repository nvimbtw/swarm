import asyncio
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, patch

import aiohttp

from swarm_client import activity
from swarm_client.activity import ActivityReporter, normalize_remote, parse_status, snapshot
from swarm_client.backend import BackendLink
from swarm_client.cli import rpc
from swarm_client.harness import IDENTITY_ENV
from swarm_client.service import Connector

ROOT = Path(__file__).resolve().parents[2]
FIXTURE = ROOT / "Backend/Swarm.Server.Tests/bin/Debug/net10.0/Swarm.Server.Tests.dll"
GIT_ENV = {**os.environ, "GIT_AUTHOR_NAME": "Test", "GIT_AUTHOR_EMAIL": "test@example.invalid",
           "GIT_COMMITTER_NAME": "Test", "GIT_COMMITTER_EMAIL": "test@example.invalid",
           "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1"}


def run_git(cwd, *args):
    return subprocess.run(["git", *args], cwd=cwd, env=GIT_ENV, check=True, capture_output=True, text=True).stdout


def make_upstream(root):
    """A repository with two committed files on main, standing in for the team's remote."""
    upstream = Path(root) / "upstream"
    upstream.mkdir()
    run_git(upstream, "init", "-q", "-b", "main")
    (upstream / "a.txt").write_text("a\n")
    (upstream / "b.txt").write_text("b\n")
    run_git(upstream, "add", ".")
    run_git(upstream, "commit", "-q", "-m", "initial")
    return upstream


def clone(upstream, path, remote_url):
    run_git(upstream.parent, "clone", "-q", str(upstream), str(path))
    run_git(path, "remote", "set-url", "origin", remote_url)
    return path


class RemoteIdentityTests(unittest.TestCase):
    def test_equivalent_remotes_share_one_credential_free_identity(self):
        for url in ["git@github.com:Team/App.git", "https://github.com/team/app",
                    "https://user:secret-token@github.com/team/app.git", "ssh://git@github.com:22/team/app/",
                    "http://GitHub.com/team/app.git/", "github.com:team/app"]:
            self.assertEqual(normalize_remote(url + "\n"), "github.com/team/app", url)
        self.assertNotIn("secret", normalize_remote("https://x-access-token:secret@github.com/a/b"))
        self.assertEqual(normalize_remote("git@gitlab.com:group/sub/project.git"), "gitlab.com/group/sub/project")

    def test_machine_local_remotes_have_no_shared_identity(self):
        for url in [None, "", "/srv/git/app.git", "../app", "file:///srv/git/app.git", "C:\\repos\\app",
                    "https://github.com/", "host:"]:
            self.assertIsNone(normalize_remote(url), url)

    def test_status_parsing_keeps_both_sides_of_renames(self):
        output = " M src/app.cs\0?? new file.txt\0R  renamed.cs\0original.cs\0D  gone.cs\0"
        self.assertEqual(parse_status(output), ["src/app.cs", "new file.txt", "renamed.cs", "original.cs", "gone.cs"])


class SnapshotTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.upstream = make_upstream(self.root)

    async def asyncTearDown(self):
        self.temp.cleanup()

    async def test_branch_changes_combine_uncommitted_untracked_and_committed_files(self):
        work = clone(self.upstream, self.root / "work", "git@github.com:Team/App.git")
        run_git(work, "checkout", "-q", "-b", "feat/login")
        (work / "a.txt").write_text("changed on the branch\n")
        run_git(work, "commit", "-q", "-am", "branch work")
        (work / "b.txt").write_text("uncommitted\n")
        (work / "docs").mkdir()
        (work / "docs" / "new notes.md").write_text("untracked\n")
        (work / "docs" / "sub").mkdir()
        with patch.dict(os.environ, {"GIT_CONFIG_GLOBAL": os.devnull}):
            result = await snapshot(str(work / "docs"))  # Any folder inside the repository.
        self.assertEqual(result, {"repo": "github.com/team/app", "branch": "feat/login",
                                  "files": ["a.txt", "b.txt", "docs/new notes.md"], "truncated": False})

    async def test_clean_checkout_reports_no_files_and_falls_back_without_remote_default(self):
        work = clone(self.upstream, self.root / "work", "https://github.com/team/app")
        self.assertEqual((await snapshot(str(work)))["files"], [])
        # No origin/HEAD, origin/main or origin/master: only uncommitted changes count.
        run_git(work, "update-ref", "-d", "refs/remotes/origin/HEAD")
        run_git(work, "update-ref", "-d", "refs/remotes/origin/main")
        run_git(work, "checkout", "-q", "-b", "topic")
        (work / "a.txt").write_text("committed\n")
        run_git(work, "commit", "-q", "-am", "topic")
        self.assertEqual((await snapshot(str(work)))["files"], [])
        (work / "b.txt").write_text("dirty\n")
        self.assertEqual((await snapshot(str(work)))["files"], ["b.txt"])

    async def test_repositories_without_remote_use_their_root_commit(self):
        local = self.root / "local"
        local.mkdir()
        run_git(local, "init", "-q", "-b", "main")
        self.assertIsNone(await snapshot(str(local)), "No remote and no commit: nothing to compare")
        (local / "x.txt").write_text("x\n")
        run_git(local, "add", ".")
        run_git(local, "commit", "-q", "-m", "root")
        root_commit = run_git(local, "rev-parse", "HEAD").strip()
        result = await snapshot(str(local))
        self.assertEqual(result["repo"], "root:" + root_commit)
        run_git(local, "checkout", "-q", "--detach")
        self.assertTrue((await snapshot(str(local)))["branch"].startswith("detached@"))

    async def test_non_repositories_and_missing_folders_report_nothing(self):
        plain = self.root / "plain"
        plain.mkdir()
        self.assertIsNone(await snapshot(str(plain)))
        self.assertIsNone(await snapshot(str(self.root / "missing")))
        self.assertIsNone(await snapshot(None))

    async def test_file_list_is_capped(self):
        work = clone(self.upstream, self.root / "work", "https://github.com/team/app")
        for index in range(activity.MAX_FILES + 20):
            (work / f"f{index:04}.txt").write_text("x")
        result = await snapshot(str(work))
        self.assertEqual(len(result["files"]), activity.MAX_FILES)
        self.assertTrue(result["truncated"])


class FakeLink:
    def __init__(self, sessions):
        self.origin, self.state, self.ws = "https://swarm.example", "connected", object()
        self.sessions = {s["registration"]["sessionId"]: s for s in sessions}
        self.sent = []
        self.overlaps = []

    async def request(self, kind, payload=None, timeout=10):
        self.sent.append((kind, payload))
        return {"type": "session.activity.recorded", "payload": {"overlaps": self.overlaps}}


def session(session_id, mode, workspace="/work"):
    return {"registration": {"sessionId": session_id, "name": session_id, "projectId": "swarm", "mode": mode},
            "workspace": workspace, "state": "registered"}


class ReporterTests(unittest.IsolatedAsyncioTestCase):
    async def test_only_swarm_sessions_report_and_only_when_something_changed(self):
        swarm, solo = session("swarm-1", "swarm"), session("solo-1", "solo")
        link = FakeLink([swarm, solo])
        reporter = ActivityReporter(SimpleNamespace(links={link.origin: link}))
        state = {"repo": "github.com/team/app", "branch": "main", "files": ["a.txt"], "truncated": False}
        with patch.object(activity, "snapshot", AsyncMock(side_effect=lambda _: dict(state))) as taken:
            link.overlaps = [{"sessionId": "teammate", "files": ["a.txt"]}]
            await reporter.report_all()
            self.assertEqual(link.sent, [("session.activity", {"sessionId": "swarm-1", **state})])
            self.assertEqual(taken.await_count, 1, "Solo workspaces are not even inspected")
            self.assertEqual(swarm["overlaps"], link.overlaps)
            self.assertNotIn("overlaps", solo)

            await reporter.report_all()
            self.assertEqual(len(link.sent), 1, "An unchanged snapshot is not sent again")
            state["files"] = ["a.txt", "b.txt"]
            await reporter.report_all()
            self.assertEqual(link.sent[-1][1]["files"], ["a.txt", "b.txt"])
            swarm["registration"]["name"] = "renamed"
            await reporter.report_all()
            self.assertEqual(len(link.sent), 3, "A registration change re-sends the snapshot")
            link.ws = object()
            await reporter.report_all()
            self.assertEqual(len(link.sent), 4, "A new socket starts without a snapshot on the backend")

            # Switching to Solo withdraws the snapshot once, then stays silent.
            swarm["registration"]["mode"] = "solo"
            await reporter.report_all()
            self.assertEqual(link.sent[-1], ("session.activity", {"sessionId": "swarm-1", "repo": None}))
            self.assertEqual(swarm.get("overlaps", []), [])
            await reporter.report_all()
            self.assertEqual(len(link.sent), 5)

    async def test_failed_sends_retry_and_unregistered_sessions_wait(self):
        pending = session("swarm-1", "swarm")
        pending["state"] = "pending"
        link = FakeLink([pending])
        link.request = AsyncMock(side_effect=aiohttp.ClientError())
        reporter = ActivityReporter(SimpleNamespace(links={link.origin: link}))
        report = {"repo": "github.com/team/app", "branch": "main", "files": [], "truncated": False}
        with patch.object(activity, "snapshot", AsyncMock(return_value=report)):
            await reporter.report_all()
            link.request.assert_not_awaited()
            pending["state"] = "registered"
            await reporter.report_all()
            await reporter.report_all()
            self.assertEqual(link.request.await_count, 2, "A failed send is retried on the next pass")

    async def test_non_repository_sessions_send_nothing(self):
        link = FakeLink([session("swarm-1", "swarm", workspace="/not/a/repo")])
        reporter = ActivityReporter(SimpleNamespace(links={link.origin: link}))
        with patch.object(activity, "snapshot", AsyncMock(return_value=None)):
            await reporter.report_all()
        self.assertEqual(link.sent, [])


class OverlapDeliveryTests(unittest.IsolatedAsyncioTestCase):
    async def test_backend_notices_update_overlaps_shown_by_swarm_status(self):
        registered = session("one", "swarm")
        link = BackendLink.__new__(BackendLink)
        link.sessions = {"one": registered}
        link.pending = {}
        overlap = {"sessionId": "two", "name": "bob-codex", "files": ["a.txt"], "fileCount": 1}

        class Socket:
            def __init__(self, messages):
                self.messages = [SimpleNamespace(type=aiohttp.WSMsgType.TEXT, data=json.dumps(m)) for m in messages]
            def __aiter__(self):
                return self
            async def __anext__(self):
                if not self.messages:
                    raise StopAsyncIteration
                return self.messages.pop(0)

        notice = {"version": 1, "id": "x", "type": "session.overlaps"}
        await link.receive(Socket([
            {**notice, "payload": {"sessionId": "unknown", "overlaps": [overlap]}},
            {**notice, "payload": {"sessionId": "one", "overlaps": [overlap]}}]))
        self.assertEqual(registered["overlaps"], [overlap])

        link.origin, link.state = "https://swarm.example", "connected"
        status = await Connector(None, None).session_tool(link, {"session_id": "one", "operation": "mcp-status"})
        self.assertEqual(status["overlaps"], [overlap])
        await link.receive(Socket([{**notice, "payload": {"sessionId": "one", "overlaps": []}}]))
        status = await Connector(None, None).session_tool(link, {"session_id": "one", "operation": "mcp-status"})
        self.assertEqual(status["overlaps"], [])


class OverlapIntegrationTests(unittest.IsolatedAsyncioTestCase):
    """Two teammates' connectors against the loopback test backend, over real git workspaces."""

    async def asyncSetUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.processes = []
        self.backend = await self.start("dotnet", str(FIXTURE), "--serve")
        self.origin = (await asyncio.wait_for(self.backend.stdout.readline(), 15)).decode().strip()
        self.http = aiohttp.ClientSession()

    async def asyncTearDown(self):
        await self.http.close()
        for process in reversed(self.processes):
            if process.returncode is None:
                process.terminate()
            try:
                await asyncio.wait_for(process.wait(), 10)
            except TimeoutError:
                process.kill()
                await process.wait()
            self.assertNotIn("Traceback", (await process.stderr.read()).decode())
        self.temp.cleanup()

    async def start(self, *command, env=None):
        process = await asyncio.create_subprocess_exec(*command, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
        self.processes.append(process)
        return process

    async def connector(self, name, owner):
        home = self.root / name
        environment = {key: value for key, value in GIT_ENV.items() if key not in IDENTITY_ENV.values()}
        service = await self.start(sys.executable, "-m", "swarm_client.cli", "--home", str(home), "serve",
                                   env={**environment, "SWARM_ACTIVITY_SECONDS": "0.2"})
        self.assertEqual(json.loads(await asyncio.wait_for(service.stdout.readline(), 10))["status"], "listening")
        call = lambda operation, **kwargs: rpc(home, {"operation": operation, "backend": self.origin, **kwargs})
        challenge = await call("pair-start")
        pairing_id = challenge["discord_command"].split(":")[-1]
        async with self.http.post(f"{self.origin}/test/approve/{pairing_id}?owner={owner}") as response:
            code = (await response.json())["code"]
        self.assertEqual((await call("pair-complete", code=code))["status"], "authenticated")
        return call

    async def eventually(self, probe, message):
        for _ in range(150):
            result = await probe()
            if result:
                return result
            await asyncio.sleep(0.1)
        self.fail(message)

    async def warnings(self):
        async with self.http.get(self.origin + "/test/overlap-warnings") as response:
            return await response.json()

    async def test_teammates_editing_the_same_file_are_both_warned_until_one_disconnects(self):
        upstream = make_upstream(self.root)
        alice_work = clone(upstream, self.root / "alice", "git@github.com:Team/App.git")
        bob_work = clone(upstream, self.root / "bob", "https://github.com/team/app")
        bob_private = clone(upstream, self.root / "bob-private", "https://github.com/team/app")
        for path in (alice_work / "a.txt", alice_work / "b.txt", bob_work / "a.txt", bob_private / "b.txt"):
            path.write_text("edited\n")

        alice = await self.connector("alice-home", "discord-test-owner")
        bob = await self.connector("bob-home", "other-user")
        connect = lambda call, name, mode, workspace: call(
            "connect", name=name, project="swarm", harness="codex", mode=mode, workspace=str(workspace),
            harness_session_id=name)
        alice_session = (await connect(alice, "alice-agent", "swarm", alice_work))["session"]["registration"]["sessionId"]
        bob_session = (await connect(bob, "bob-agent", "swarm", bob_work))["session"]["registration"]["sessionId"]
        # Bob's Solo session also edits b.txt, which Alice changes too: Solo sessions report nothing.
        await connect(bob, "bob-solo", "solo", bob_private)

        warnings = await self.eventually(self.warnings, "No overlap warning was published")
        await asyncio.sleep(1)  # Several more report cycles: no duplicate warning.
        warnings = await self.warnings()
        self.assertEqual(len(warnings), 1, warnings)
        self.assertEqual(warnings[0]["files"], ["a.txt"])
        self.assertEqual(warnings[0]["repo"], "github.com/team/app")
        self.assertEqual({warnings[0]["first"]["name"], warnings[0]["second"]["name"]}, {"alice-agent", "bob-agent"})

        async def overlaps(call, session_id):
            status = await call("mcp-status", session_id=session_id)
            return status.get("overlaps")
        seen_by_alice = await self.eventually(lambda: overlaps(alice, alice_session), "Alice never saw the overlap")
        seen_by_bob = await self.eventually(lambda: overlaps(bob, bob_session), "Bob never saw the overlap")
        self.assertEqual((seen_by_alice[0]["name"], seen_by_alice[0]["ownerId"], seen_by_alice[0]["files"]),
                         ("bob-agent", "other-user", ["a.txt"]))
        self.assertEqual(seen_by_bob[0]["sessionId"], alice_session)
        self.assertEqual(seen_by_bob[0]["branch"], "main")

        await bob("disconnect", session_id=bob_session)

        async def cleared():
            return await overlaps(alice, alice_session) == []
        await self.eventually(cleared, "Alice's overlap was not cleared when Bob's agent disconnected")


if __name__ == "__main__":
    unittest.main()
