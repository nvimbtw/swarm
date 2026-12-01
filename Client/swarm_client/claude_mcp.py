"""Claude Code's stdio MCP Channels extension."""
import asyncio
from contextlib import asynccontextmanager
import os
import uuid
from typing import Literal

from mcp.server.stdio import stdio_server
from mcp.types import Notification, NotificationParams

from .cli import rpc


class ChannelEvent(NotificationParams):
    content: str
    meta: dict[str, str]


class ClaudeChannelMcp:
    def __init__(self, home, binding):
        self.home, self.binding = home, binding
        self.hook_id = str(uuid.UUID(os.environ.get("SWARM_CLAUDE_HOOK_ID", "")))
        self.receiver = str(uuid.uuid4())
        self.task = None

    @asynccontextmanager
    async def lifespan(self, _server):
        try:
            yield
        finally:
            if self.task:
                self.task.cancel()
                await asyncio.gather(self.task, return_exceptions=True)

    def start_polling(self, session):
        if self.task is None or self.task.done():
            self.task = asyncio.create_task(self.poll(session))

    async def connector_call(self, operation, **fields):
        return await rpc(self.home, {**self.binding, "receiver": self.receiver, "hook_id": self.hook_id,
                                     "operation": operation, **fields})

    async def poll(self, session):
        while True:
            try:
                result = await self.connector_call("claude-poll")
                if event := result.get("event"):
                    await session.send_notification(
                        Notification[ChannelEvent, Literal["notifications/claude/channel"]](
                            method="notifications/claude/channel", params=ChannelEvent(**event)))
            except (OSError, TimeoutError, ValueError):
                # The connector may be restarting. A claimed event is never
                # requested again, even if its response was lost.
                pass
            await asyncio.sleep(1)


async def run_claude_mcp(server):
    async with stdio_server() as (reader, writer):
        low_level = server._mcp_server
        await low_level.run(reader, writer, low_level.create_initialization_options(
            experimental_capabilities={"claude/channel": {}}))
