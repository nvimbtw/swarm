"""Control T3's existing local thread using its authenticated CLI."""
import asyncio
from collections import defaultdict
import json
from pathlib import Path

from .harness import HarnessError, prompt_text, validate_queue_options
from .mcp_setup import T3_SERVER_NAME, server_command
from .protocol import MAX_OUTPUT_CHARS

MAX_CLI_BYTES = 1024 * 1024
# `t3 thread show` reports a deleted or unknown thread on stderr with this text.
GONE_MARKER = b"no longer available"


class T3Adapter:
    def __init__(self, executable, base_dir):
        self.executable, self.base_dir = executable, base_dir
        self.workers = set()
        self.pending = defaultdict(int)
        self.locks = {}

    async def call(self, verb, *arguments, timeout=8, message=None):
        base_dir = ["--base-dir", self.base_dir] if self.base_dir else []
        process = None
        try:
            async with asyncio.timeout(timeout):
                process = await asyncio.create_subprocess_exec(
                    self.executable, "thread", verb, "--json", *base_dir, *arguments,
                    stdin=asyncio.subprocess.PIPE if message is not None else asyncio.subprocess.DEVNULL,
                    stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.PIPE)
                if message is not None:
                    process.stdin.write(message.encode())
                    await process.stdin.drain()
                    process.stdin.close()
                output = bytearray()

                async def read_output():
                    while chunk := await process.stdout.read(65536):
                        output.extend(chunk)
                        if len(output) > MAX_CLI_BYTES:
                            raise ValueError("T3 response too large")

                async def read_errors():
                    kept = bytearray()
                    while chunk := await process.stderr.read(65536):
                        kept.extend(chunk[:max(0, 65536 - len(kept))])
                    return bytes(kept)

                # Drain stderr concurrently so a chatty CLI cannot block on a full pipe.
                _, errors = await asyncio.gather(read_output(), read_errors())
                await process.wait()
                if message is None and process.returncode:
                    if GONE_MARKER in errors:
                        raise HarnessError("t3_thread_gone")
                    raise ValueError("T3 read failed")
                result = json.loads(output)
                if not isinstance(result, list if verb == "list" else dict):
                    raise ValueError("Invalid T3 response")
                return result
        except (OSError, TimeoutError, ValueError):
            code = "delivery_unknown" if message is not None else "t3_thread_unavailable_check_local_cli"
            raise HarnessError(code) from None
        finally:
            if process and process.returncode is None:
                try:
                    process.kill()
                except ProcessLookupError:
                    pass
                await process.communicate()

    async def attach(self, session):
        thread_id = session["harness_session_id"]
        data = await self.call("show", "--messages", "0", "--", thread_id)
        thread = data.get("thread", {})
        if thread.get("threadId") != thread_id or thread.get("archived"):
            raise HarnessError("t3_thread_unavailable")
        workspace = Path(session["workspace"])
        if worktree := thread.get("worktreePath"):
            if Path(worktree).resolve() != workspace:
                raise HarnessError("t3_workspace_mismatch")
        else:
            # Resolve the selected path via T3. Identity still comes exclusively
            # from the exact thread ID supplied by the conversation.
            threads = await self.call("list", "--project", str(workspace))
            if not any(t.get("threadId") == thread_id for t in threads):
                raise HarnessError("t3_workspace_mismatch")

    async def describe(self, session):
        return {"models": [], "deliveryModes": ["queue"]}

    async def inspect(self, session):
        """A settled, archived or deleted thread has ended; CLI failures are unknown."""
        try:
            data = await self.call("show", "--messages", "0", "--", session["harness_session_id"])
        except HarnessError as error:
            if str(error) == "t3_thread_gone":
                return {"alive": False}
            raise
        thread = data.get("thread", {})
        if thread.get("threadId") != session["harness_session_id"]:
            return {"alive": None}
        return {"alive": not (thread.get("archived") or thread.get("settled")), "model": thread.get("model")}

    async def submit(self, session, request, emit, is_current, acknowledged):
        validate_queue_options(request)
        thread_id = session["harness_session_id"]
        if self.pending[thread_id] >= 20:
            raise HarnessError("session_queue_full")
        self.pending[thread_id] += 1
        lock = self.locks.setdefault(thread_id, asyncio.Lock())

        async def deliver():
            try:
                async with lock:
                    if acknowledged:
                        await acknowledged.wait()
                    if not is_current():
                        await emit({"status": "failed", "error": "request_cancelled"})
                        return
                    await self.attach(session)
                    if not is_current():
                        await emit({"status": "failed", "error": "request_cancelled"})
                        return
                    result = await self.call("send", "--wait", "--", thread_id, "-",
                                             timeout=3600, message=prompt_text(request))
                    await emit(self.result(thread_id, result))
            except HarnessError as error:
                status = "unknown" if str(error) == "delivery_unknown" else "failed"
                await emit({"status": status, "error": str(error)})
            except (KeyError, TypeError, AttributeError):
                await emit({"status": "unknown", "error": "t3_protocol_error"})
            finally:
                self.pending[thread_id] -= 1
                if not self.pending[thread_id]:
                    del self.pending[thread_id]
                    del self.locks[thread_id]

        task = asyncio.create_task(deliver())
        self.workers.add(task)
        task.add_done_callback(self.workers.discard)
        return {"status": "queued"}

    @staticmethod
    def result(thread_id, result):
        if result.get("threadId") != thread_id or not isinstance(result.get("runId"), str):
            raise HarnessError("delivery_unknown")
        status = result.get("status")
        if status == "completed":
            reply = result.get("reply") or ""
            return {"status": "completed", "output": reply[-MAX_OUTPUT_CHARS:],
                    "truncated": len(reply) > MAX_OUTPUT_CHARS}
        if status == "waiting":
            return {"status": "unknown", "error": "t3_waiting_for_local_input"}
        if status in {"interrupted", "cancelled", "rolled_back"}:
            return {"status": "interrupted"}
        if status == "failed":
            return {"status": "failed", "error": "t3_run_failed"}
        raise HarnessError("delivery_unknown")

    async def setup_mcp(self, home, session):
        if session.get("mcp", {}).get("ready"):
            return session["mcp"]
        command, *args = server_command(home, "t3")
        return {"ready": False, "state": "verify_in_thread", "server_name": T3_SERVER_NAME,
                "server_config": {"command": command, "args": args},
                "hint": f"Add the Swarm stdio server as '{T3_SERVER_NAME}' in T3 Settings → MCP servers "
                        "(or t3_mcp_server_update). Not 'swarm': that name collides with the Codex config "
                        "entry on Codex threads. Then call swarm_status in this thread. If the tools or "
                        "thread identity are missing, restart the provider session for this same T3 thread "
                        "and verify again."}

    async def close(self):
        for task in list(self.workers):
            task.cancel()
        await asyncio.gather(*self.workers, return_exceptions=True)
