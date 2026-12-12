"""Queue and steer requests on an existing Codex daemon session."""
import asyncio
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from .codex_rpc import CodexError, CodexRpc
from .harness import EmitUpdate, StartedConversationError, prompt_text
from .mcp_setup import ensure_mcp
from .protocol import MAX_SESSIONS, delivery_failure


@dataclass
class QueuedRequest:
    payload: dict
    emit: EmitUpdate
    is_current: Callable[[], bool]
    acknowledged: asyncio.Event | None


class CodexAdapter:
    def __init__(self, rpc: CodexRpc):
        self.rpc = rpc
        self.queues = {}
        self.workers = {}
        self.tasks = set()
        self.mcp_lock = asyncio.Lock()

    async def attach(self, session):
        await self.rpc.connect()
        thread_id = session["harness_session_id"]
        thread = (await self.rpc.call("thread/read", {"threadId": thread_id}))["thread"]
        if Path(thread["cwd"]).resolve() != Path(session["workspace"]).resolve():
            raise CodexError("codex_workspace_mismatch")
        if thread.get("canAcceptDirectInput") is None:
            raise CodexError("codex_session_not_loaded_on_daemon")
        if thread["canAcceptDirectInput"] is False:
            raise CodexError("codex_input_not_supported")
        if thread_id not in self.rpc.watched and len(self.rpc.watched) >= MAX_SESSIONS:
            raise CodexError("codex_session_limit")
        try:
            await self.rpc.call("thread/queue/list", {"threadId": thread_id, "limit": 1})
        except CodexError as error:
            raise CodexError("codex_queue_api_unavailable") from error
        # Subscribe only after confirming this daemon already owns the live thread.
        await self.rpc.call("thread/resume", {"threadId": thread_id, "excludeTurns": True})
        self.rpc.watched.add(thread_id)

    async def inspect(self, session):
        """An unloaded (or unknown) thread has ended on this daemon; transport failures are unknown."""
        await self.rpc.connect()
        try:
            thread = (await self.rpc.call("thread/read", {"threadId": session["harness_session_id"]}))["thread"]
        except CodexError as error:
            if error.rpc_message and "not found" in error.rpc_message.lower():
                return {"alive": False}
            raise
        if thread.get("status", {}).get("type") == "notLoaded":
            return {"alive": False}
        return {"alive": True, "model": thread.get("model")}

    async def catalog(self):
        models, cursor = [], None
        for _ in range(5):
            result = await self.rpc.call("model/list", {"cursor": cursor, "limit": 100})
            models.extend({
                "id": model["model"],
                "name": model["displayName"][:100],
                "reasoning": [option["reasoningEffort"] for option in model["supportedReasoningEfforts"]],
            } for model in result["data"] if not model.get("hidden"))
            cursor = result.get("nextCursor")
            if not cursor:
                break
        return models[:100]

    async def describe(self, session):
        await self.attach(session)
        thread = (await self.rpc.call("thread/read", {"threadId": session["harness_session_id"]}))["thread"]
        return {"model": thread.get("model"), "reasoning": thread.get("reasoningEffort"),
                "models": await self.catalog(), "deliveryModes": ["queue", "inject"]}

    async def start(self, workspace, name, model=None, effort=None):
        """Start a new, empty thread on this daemon in `workspace`; returns its thread ID.

        The thread stays loaded on the shared daemon, so `codex resume <id>` opens it locally."""
        await self.rpc.connect()
        if model or effort:
            models = await self.catalog()
            if model and not any(m["id"] == model for m in models):
                raise CodexError("unsupported_model_or_reasoning")
            if effort and not any(effort in m["reasoning"] for m in models if not model or m["id"] == model):
                raise CodexError("unsupported_model_or_reasoning")
        try:
            # Starting loads the thread's configuration and MCP servers, which can take longer than a read.
            result = await self.rpc.call("thread/start", {"cwd": workspace, **({"model": model} if model else {})},
                                         timeout=30)
            thread_id = result["thread"]["id"]
        except CodexError as error:
            if str(error) == "delivery_unknown":
                raise CodexError("codex_start_unconfirmed_check_codex") from None
            raise CodexError("codex_start_failed") from None
        if effort:
            try:
                await self.rpc.call("thread/settings/update", {"threadId": thread_id, "effort": effort})
            except CodexError:
                raise StartedConversationError("codex_effort_not_applied") from None
        try:
            await self.rpc.call("thread/name/set", {"threadId": thread_id, "name": name})
        except CodexError:
            pass  # The name is a local convenience; Swarm already knows the session by its own name.
        return thread_id

    async def submit(self, session, request, emit, is_current=lambda: True, acknowledged=None):
        options = await self.describe(session)
        self.validate_options(request, options)
        thread_id = session["harness_session_id"]
        if request["delivery"] == "inject":
            return await self.inject(thread_id, request, emit)
        queue = self.queues.setdefault(thread_id, asyncio.Queue(maxsize=20))
        if queue.full():
            raise CodexError("session_queue_full")
        queue.put_nowait(QueuedRequest(request, emit, is_current, acknowledged))
        worker = self.workers.get(thread_id)
        if worker is None or worker.done():
            self.workers[thread_id] = self.start_task(self.drain(thread_id, queue))
        return {"status": "queued"}

    @staticmethod
    def validate_options(request, options):
        if not (request.get("model") or request.get("reasoning")):
            return
        if request["delivery"] == "inject":
            raise CodexError("inject_cannot_change_model_or_reasoning")
        model_id = request.get("model") or options["model"]
        model = next((model for model in options["models"] if model["id"] == model_id), None)
        if model is None or (request.get("reasoning") and request["reasoning"] not in model["reasoning"]):
            raise CodexError("unsupported_model_or_reasoning")

    async def inject(self, thread_id, request, emit):
        turns = await self.rpc.call("thread/turns/list", {
            "threadId": thread_id, "limit": 1, "sortDirection": "desc", "itemsView": "notLoaded",
        })
        active = next((turn for turn in turns["data"] if turn["status"] == "inProgress"), None)
        if active is None:
            raise CodexError("no_active_turn_use_queue")
        record = self.rpc.track_turn(thread_id, active["id"])
        previous = set(record.messages)
        result = await self.rpc.call("turn/steer", {
            "threadId": thread_id, "expectedTurnId": active["id"],
            "input": self.prompt_input(request), "clientUserMessageId": request["requestId"],
        })
        self.start_task(self.observe(thread_id, result["turnId"], record, emit, previous))
        return {"status": "injected", "turnId": result["turnId"]}

    @staticmethod
    def prompt_input(request):
        return [{"type": "text", "text": prompt_text(request)}]

    async def setup_mcp(self, home, session):
        async with self.mcp_lock:
            return await ensure_mcp(self.rpc, home, session)

    async def drain(self, thread_id, queue):
        while not queue.empty():
            queued = queue.get_nowait()
            try:
                if queued.acknowledged:
                    await queued.acknowledged.wait()
                await self.deliver_queued(thread_id, queued)
            except CodexError as error:
                await queued.emit(delivery_failure(str(error)))
            except (OSError, ValueError, KeyError, TypeError):
                await queued.emit({"status": "unknown", "error": "codex_protocol_error"})
            finally:
                queue.task_done()

    async def deliver_queued(self, thread_id, queued):
        await self.wait_until_idle(thread_id, queued.is_current, wait_for_native_queue=True)
        settings = {"threadId": thread_id}
        for source, target in (("model", "model"), ("reasoning", "effort")):
            if queued.payload.get(source):
                settings[target] = queued.payload[source]
        if not queued.is_current():
            raise CodexError("request_cancelled")
        if len(settings) > 1:
            await self.rpc.call("thread/settings/update", settings)
        request_id = queued.payload["requestId"]
        request_key = (thread_id, request_id)
        # The native UI can consume a submission immediately, before queue/add
        # replies. Start correlating user-message notifications before publishing it.
        self.rpc.requests[request_key] = None
        try:
            try:
                response = await self.rpc.call("thread/queue/add", {
                    "threadId": thread_id, "clientUserMessageId": request_id,
                    "input": self.prompt_input(queued.payload),
                })
            except CodexError:
                turn_id = await self.reconcile_submission(thread_id, request_id)
                if turn_id is None:
                    raise
            else:
                submission_id = response["queuedSubmission"]["id"]
                turn_id = await self.start_native_submission(thread_id, submission_id, request_id, queued.is_current)
            if turn_id is None:
                await queued.emit({"status": "unknown", "error": "native_queue_check_local_codex"})
                return
            await queued.emit({"status": "started", "turnId": turn_id})
            await self.observe(thread_id, turn_id, self.rpc.track_turn(thread_id, turn_id), queued.emit)
        finally:
            self.rpc.requests.pop(request_key, None)

    async def wait_until_idle(self, thread_id, is_current, *, wait_for_native_queue=False):
        while is_current():
            thread = (await self.rpc.call("thread/read", {"threadId": thread_id}))["thread"]
            status = thread["status"]["type"]
            if status in {"notLoaded", "systemError"}:
                raise CodexError("codex_session_unavailable")
            if status == "idle":
                if not wait_for_native_queue:
                    return
                native = await self.rpc.call("thread/queue/list", {"threadId": thread_id, "limit": 1})
                if not native["data"]:
                    return
            await asyncio.sleep(0.5)
        raise CodexError("request_cancelled")

    async def start_native_submission(self, thread_id, submission_id, request_id, is_current):
        while is_current():
            known_turn = self.rpc.requests.get((thread_id, request_id))
            if known_turn:
                return known_turn
            try:
                result = await self.rpc.call("thread/queue/start", {
                    "threadId": thread_id, "queuedSubmissionId": submission_id,
                })
                return result["turn"]["id"]
            except CodexError as error:
                known_turn = await self.reconcile_submission(thread_id, request_id)
                if known_turn:
                    return known_turn
                # Only a definite idle-precondition failure is safe to retry. A lost
                # reply or an entry consumed by the CLI must never be re-enqueued.
                if "already has an active or pending turn" not in error.rpc_message:
                    return None
                try:
                    await self.wait_until_idle(thread_id, is_current)
                except CodexError:
                    return None
        return None

    async def reconcile_submission(self, thread_id, request_id):
        """Adopt a CLI-started turn by exact clientId, without replaying input."""
        try:
            async with asyncio.timeout(3):
                for _ in range(4):
                    known_turn = self.rpc.requests.get((thread_id, request_id))
                    if known_turn:
                        return known_turn
                    recent = await self.rpc.call("thread/turns/list", {
                        "threadId": thread_id, "limit": 10, "sortDirection": "desc", "itemsView": "summary",
                    })
                    for turn in recent["data"]:
                        if any(item.get("type") == "userMessage" and item.get("clientId") == request_id
                               for item in turn.get("items", [])):
                            self.rpc.hydrate_turn(thread_id, turn)
                            return turn["id"]
                    await asyncio.sleep(0.1)
        except (CodexError, TimeoutError):
            pass
        return None

    async def observe(self, thread_id, turn_id, record, emit, previous=frozenset()):
        await record.completed.wait()
        await emit({"status": record.status, "turnId": turn_id, "output": record.output_since(previous)})
        self.rpc.turns.pop((thread_id, turn_id), None)

    def start_task(self, coroutine):
        task = asyncio.create_task(coroutine)
        self.tasks.add(task)
        task.add_done_callback(self.tasks.discard)
        return task

    async def close(self):
        # Cancelling connector observers/workers does not cancel accepted Codex turns.
        for task in list(self.tasks):
            task.cancel()
        await asyncio.gather(*self.tasks, return_exceptions=True)
        await self.rpc.close()
