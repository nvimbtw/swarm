import unittest
from unittest.mock import AsyncMock

from swarm_client.claude import Channel, ClaudeAdapter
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
