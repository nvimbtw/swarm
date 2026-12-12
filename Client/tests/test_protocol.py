import copy
import json
import unittest

from swarm_client.harness import prompt_text
from swarm_client.protocol import MAX_MESSAGE_BYTES, encode_message


class MessageEncodingTests(unittest.TestCase):
    def test_escaped_output_fits_frame_without_mutating_cached_result(self):
        message = {"version": 1, "id": "event", "type": "agent.event", "payload": {
            "requestId": "request", "sessionId": "session", "output": "\x00🌍" * 16000,
        }}
        original = copy.deepcopy(message)
        encoded = encode_message(message)
        self.assertLessEqual(len(encoded.encode()), MAX_MESSAGE_BYTES)
        result = json.loads(encoded)
        self.assertEqual(result["payload"]["requestId"], "request")
        self.assertTrue(result["payload"]["truncated"])
        self.assertEqual(message, original)

    def test_oversized_prompt_is_rejected_instead_of_truncated(self):
        with self.assertRaisesRegex(ValueError, "message_too_large"):
            encode_message({"payload": {"prompt": "x" * MAX_MESSAGE_BYTES}})


class PromptTextTests(unittest.TestCase):
    def test_answers_to_questions_are_identified(self):
        text = prompt_text({"requestId": "r-1", "senderId": "42", "requestKind": "answer", "questionId": 7,
                            "channelId": "123", "promptMessageId": "900", "prompt": "[Swarm answer to question 7] Yes"})
        self.assertTrue(text.startswith("[Swarm answer r-1 to your question 7; answered by Discord user 42]"))
        self.assertIn("discord_ask_question", text)
        self.assertIn("Discord channel/thread: 123", text)
        self.assertTrue(text.endswith("[Swarm answer to question 7] Yes"))
