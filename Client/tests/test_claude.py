import tempfile
import unittest
from unittest.mock import AsyncMock
import uuid

from swarm_client.claude import Channel, ClaudeAdapter, identity_file, session_hook
from swarm_client.harness import HarnessError


class ClaudeQueueTests(unittest.IsolatedAsyncioTestCase):
    async def test_expired_receiver_does_not_replay_claimed_prompts(self):
        adapter = ClaudeAdapter()
        session = {"registration": {"sessionId": "session"}}
        channel = adapter.channels["session"] = Channel()
        probe = await adapter.poll(session, "first")
        await adapter.reply(session, "first", probe["meta"]["request_id"], "")
        request = {"requestId": "discord-request", "prompt": "Do work", "senderId": "owner", "delivery": "queue"}
        result, waiting = AsyncMock(), AsyncMock()
        await adapter.submit(session, request, result, lambda: True, None)
        await adapter.submit(session, {**request, "requestId": "waiting"}, waiting, lambda: True, None)
        self.assertEqual((await adapter.poll(session, "first"))["meta"]["request_id"], "discord-request")
        self.assertIsNone(await adapter.poll(session, "first"))
        with self.assertRaisesRegex(HarnessError, "claude_channel_receiver_conflict"):
            await adapter.poll(session, "second")

        channel.expires = 0
        new_probe = await adapter.poll(session, "second")
        self.assertNotEqual(probe["meta"]["request_id"], new_probe["meta"]["request_id"])
        result.assert_awaited_once_with({"status": "unknown", "error": "claude_reply_unknown_check_local_session"})
        waiting.assert_awaited_once_with({"status": "failed", "error": "claude_channel_unavailable"})
        await adapter.reply(session, "second", new_probe["meta"]["request_id"], "")
        self.assertIsNone(await adapter.poll(session, "second"))


class ClaudeLivenessTests(unittest.IsolatedAsyncioTestCase):
    async def test_session_end_and_clear_end_the_conversation(self):
        adapter = ClaudeAdapter()
        with tempfile.TemporaryDirectory() as home:
            receiver, native = str(uuid.uuid4()), str(uuid.uuid4())
            session = {"harness_session_id": native, "registration": {"sessionId": "s"},
                       "claude_identity": str(identity_file(home, receiver))}
            self.assertEqual(await adapter.inspect({**session, "claude_identity": None}), {"alive": None})
            session_hook(home, receiver, {"hook_event_name": "SessionStart", "session_id": native,
                                          "cwd": home, "model": "claude-opus-5-5"})
            self.assertEqual(await adapter.inspect(session), {"alive": True, "model": "claude-opus-5-5"})
            # /clear starts another conversation behind the same hook receiver.
            session_hook(home, receiver, {"hook_event_name": "SessionStart", "session_id": str(uuid.uuid4()),
                                          "cwd": home})
            self.assertEqual(await adapter.inspect(session), {"alive": False})
            session_hook(home, receiver, {"hook_event_name": "SessionEnd"})
            self.assertEqual(await adapter.inspect(session), {"alive": False})
