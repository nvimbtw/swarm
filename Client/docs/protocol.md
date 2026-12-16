# Connector protocol and delivery

The backend owns Discord identity, authorization, and result destinations. The local connector owns workspace paths, native conversation IDs, and harness control. One outbound `/ws/sessions` WebSocket per authenticated backend origin carries all registration, request, and result messages for that installation. Codex control uses a separate local Unix WebSocket; it never connects to the backend itself.

## Code map

| Module | Responsibility |
| --- | --- |
| `cli.py` | CLI arguments, current-thread identity, local RPC, connection readiness. |
| `service.py` | Private Unix RPC server, pairing, attachments, backend/adapter lifetime. |
| `backend.py` | Shared authenticated socket, reconnect, correlation, deduplication, local delivery checks. |
| `protocol.py` | Wire limits, result encoding, delivery failure classification. |
| `harness.py` | Adapter contract and shared Discord prompt context. |
| `claude.py`, `claude_mcp.py` | Claude Code Channels, session identity hooks, and correlated replies. |
| `t3.py` | Local T3 CLI attachment, queued send, and correlated completion. |
| `codex_rpc.py` | Codex WebSocket handshake, RPC replies, bounded turn-result observation. |
| `codex.py` | Model validation, one queue worker per native thread, atomic queue start, steering. |
| `mcp.py` | Stdio tools bound by per-call native thread metadata or explicit startup binding; forwards calls via private connector RPC. |
| `discord_images.py` | Optional bounded downloads of Discord CDN attachments for stdio MCP. |
| `workspace_tools.py` | Explicit initiative/work-item (Jira) and document tool schemas; shared operation allowlist. |
| `mcp_setup.py` | Native config registration, live MCP refresh, inventory and connection verification. |
| `activity.py` | Git snapshots of Swarm-mode workspaces and change-only `session.activity` reports. |
| `SessionSocketController` | Authenticated backend transport, frame bounds, serialized sends. |
| `SessionRegistry` | Installation ownership, reconnect rebinding, Solo/Swarm availability. |
| `AgentRouter` | Request admission, acknowledgment waiters, authenticated event routing. |
| `AgentCommand`, `AgentAutocomplete` | Discord interaction and caller-scoped choices. |
| `SpawnCommand`, `AgentSpawner` | `/spawn`: owner-only machine choice, `agent.spawn` exchange, default worker and first prompt. |
| `AgentDiscordPublisher` | Bounded Discord publication outside the socket receive loop. |
| `DiscordChatService`, `DiscordChatClient` | Session/transport binding, Discord permission checks, history, posting and reactions. |
| `OverlapTracker`, `OverlapPublisher` | In-memory activity snapshots, overlap detection and dedupe; silent `#agents` posts and `session.overlaps` notices. |

## Pairing and registration

Pairing uses `POST /api/pairing/start` (`machineId`, `machineName`) and `POST /api/pairing/complete` (`pairingId`, connector `secret`, Discord `code`). Only the authenticated `/swarm-pair` interaction approves a challenge. The backend stores hashed credentials in SQLite; pairing the same owner/machine replaces its credential.

The connector authenticates `/ws/sessions` with `Authorization: Bearer <credential>`. The server begins with:

```json
{"type":"hello","version":1,"ownerId":"discord-user-id"}
```

Every subsequent envelope contains `version: 1`, `id`, `type`, and, when needed, `payload`. Client requests and their replies share an envelope ID:

| Request | Payload | Reply |
| --- | --- | --- |
| `session.register` | `sessionId`, `name`, `projectId`, `harness`, `mode`, `control`, optional `model` (display only) | `session.registered` |
| `session.unregister` | `sessionId` | `session.unregistered`, with `removed` |
| `session.list` | None | `session.listed`, with owner-scoped registrations |
| `ping` | None | `pong` |
| `discord.channel` | `sessionId`, `channelId` | `discord.result` with channel metadata |
| `discord.read` | `sessionId`, `channelId`, optional `limit` (1–50), either `beforeMessageId` or `afterMessageId` | `discord.result` with `channel`, chronological `messages`, `nextBeforeMessageId`, `nextAfterMessageId` |
| `discord.send` | `sessionId`, `channelId`, `content` (1–1,800 chars), optional `replyToMessageId` | `discord.result` with `channelId`, `messageId`, `url` |
| `discord.react` | `sessionId`, `channelId`, `messageId`, optional `emoji` (defaults to 👍) | `discord.result` with `channelId`, `messageId`, `emoji` |
| `discord.emojis` | `sessionId`, `channelId`, optional `query` (up to 32 chars), `limit` (1–50, defaults to 20), `afterEmojiId` | `discord.result` with `guildId`, `emojis`, `nextAfterEmojiId` |
| `workspace.<entity>.<action>` | Connector-bound `sessionId`, action fields described below | `workspace.result` with `item`, deletion confirmation, or `items`/`total`/`nextAfterId` |
| `agent.list`, `agent.send`, `agent.result` | Connector-bound `sessionId`, fields described under [agent-to-agent requests](#agent-to-agent-requests) | `agent.result` |
| `question.ask` | Connector-bound `sessionId`, `question` (1–1,500 chars), optional `options` (≤ 5, 1–80 chars, distinct), `channelId`, `replyToMessageId`, `requestId` | `question.result` with `questionId`, `status`, `channelId`, `messageId`, `url`, `requestId`, `expiresAt`, `next` ([ask and wait](#ask-and-wait-questions)) |
| `session.activity` | `sessionId`, `repo` (null withdraws), `branch`, `files`, `truncated`; see [overlap warnings](#overlap-warnings) | `session.activity.recorded`, with `overlaps` |

Errors use `type: error` with an `error` code. The unauthenticated `/ws` greeting demo is unrelated to this protocol.

A registration's identity comes from its bearer credential. Session ID collisions across installations are rejected. The same installation may rebind its ID during reconnect; cleanup of the old transport cannot remove the new registration. Disconnect removes that connection's registrations.

## Agent-controlled Discord chat

Chat RPC travels in the connector-to-backend direction over the **existing session WebSocket**, with normal envelope ID correlation. There is no second backend HTTP/MCP listener, token in the harness, or per-tool backend connection. The stdio MCP process calls the existing user-only Unix connector socket. Codex automatic calls carry `threadId` from per-call MCP metadata. T3 uses the ID supplied to its thread’s stdio MCP process. Claude uses the session ID supplied to stdio and checks it against the current session ID and workspace written by its lifecycle hooks. The connector resolves exactly one matching registered native attachment across its backends; it rejects absent or ambiguous identity. Every automatic binding requires an exact harness identity. Manual startup configuration can instead bind one Swarm session or one unambiguous native-thread/workspace attachment. Tool arguments cannot select a different session. Processes running as the same OS user remain inside the connector's local trust boundary.

Native `connect` installs the generic `swarm mcp --auto` stdio configuration with the selected daemon's `config/value/write`, then uses `config/mcpServer/reload` to refresh loaded threads. The shared registration contains the connector home and Python entry point, not a pinned conversation, backend credential, or project. Reconnecting preserves other servers and avoids redundant configuration writes. An unrelated `swarm` entry is never overwritten. Configuration and verification run outside the backend registration lock, so the MCP callback can query the local service during setup. Setup is serialized per daemon adapter and bounded to 25 seconds; local connect RPC permits 60 seconds for attachment, registration, and setup.

Native Codex MCP readiness requires the selected thread's inventory to advertise the eight status/chat tools (including `discord_ask_question`), the three agent-to-agent tools and all fifteen workspace tools and a successful `swarm_status` call returning the same Swarm session ID and a connected backend. This call stays local and does not publish to Discord. The result is exposed as `mcp.ready` separately from registration and prompt-delivery readiness. Unsupported APIs, conflicts, missing tools, and failed verification report failure without starting, transferring, or restarting a harness conversation. Metadata-only sessions retain manual MCP setup.

T3 exposes a stdio spec for host or project settings. Claude exposes a launch-scoped resume command with Channels enabled and identity lifecycle hooks. In both paths the installed server's `swarm_status` call must reach the exact registered attachment before Swarm reports MCP ready. Claude must also complete a live Channels round trip before the backend advertises Discord control.

The backend requires the session to belong to this authenticated connection; control capability is not required for MCP. The session's paired Discord owner determines guild access, regardless of Solo/Swarm mode. NetCord evaluates roles and channel overwrites, including thread parent permissions; private threads also require membership or thread-management rights. The Discord REST API enforces the bot's own access. Chat access is not scoped by project label or by the user who most recently sent `/agent`.

`channelId` addresses either an existing guild text channel or a thread. A send contains one attributed Discord message, with mentions disabled and an optional reply reference that fails when the target no longer exists. Archived/locked thread writes are rejected without changing thread state.

History returns message/author IDs as strings, names, bot flags, content, timestamps, `replyToMessageId`, embed `footer` text, and up to five attachments per message with names, URLs, media types and sizes when available. Cursors are exclusive snowflake IDs. The default and `beforeMessageId` reads take the newest eligible messages, with `nextBeforeMessageId` set to the oldest returned ID when there is more history. An `afterMessageId` read takes the earliest eligible replies and offers the oldest returned ID for walking backward. `nextAfterMessageId` is the newest returned ID, the input after-cursor on an empty poll, or null for empty history without an after-cursor. Polling does not report edits or deletions of older messages. The serialized message list stays below 54 KiB, reserving room for the response envelope within the 64 KiB wire limit. When the bound shortens a page, cursors refer to delivered messages. An individual oversized message fails explicitly.

The MCP-only `include_images` option defaults to false. The backend and Unix connector RPC carry only metadata. After a successful authorized read, the stdio process scans attachments from newest messages to oldest and fetches candidate PNG, JPEG, WebP, and GIF files over HTTPS from `cdn.discordapp.com` and `media.discordapp.net`. Redirects, credentials in URLs, and proxy environment settings are disabled. The process checks media type and file signature, enforces 4 MiB per image and 8 MiB across up to three included images, and uses a six-second download window with up to three seconds per request. Image bytes travel only in native stdio MCP image blocks, alongside the JSON text block and structured result. `imageResults` is empty when images are disabled. Otherwise its entries identify the message and zero-based attachment index, and give the status, reason when skipped or unavailable, and zero-based image block index when included. CDN failures leave the metadata read intact. Treat all returned content as untrusted data.

MCP posts and automatic results share an embed footer format beneath the body: agent name; paired owner name and ID; harness; project; machine name and ID; session UUID; and channel/thread name and ID. Automatic results add the request UUID, status, and split-message part number. The bot needs Embed Links permission. MCP attribution is derived from the authenticated live registration; the agent cannot override it in tool arguments. The router snapshots attribution with the pending request, preserving the original identity after rename or disconnect. Discord name lookups are best-effort with ID fallbacks; no native harness IDs or workspace paths are added to the footer.

Up to 16 chat operations per connection run independently of the receive loop, each with an eight-second deadline, so Discord REST does not block harness requests, acknowledgments, or registrations. The connector waits ten seconds for a correlated backend response. Lost connections/timeouts on sends return uncertain delivery and are not retried or replayed. There is no durable chat idempotency store. Read the destination before resending. Read calls are snapshots, not live subscriptions; `/agent` remains the mechanism for waking the harness.

`discord.react` adds the shared bot's reaction to an existing message. Unicode sequences are preserved, including joiners, skin tones and variation selectors. Custom emoji in `<:name:id>`, `<a:name:id>`, or `name:id` form are normalized to `name:id`. The backend URL-encodes the emoji for Discord. Both the paired owner and bot need Read Message History and need Add Reactions when introducing that emoji to the message. Archived or locked threads reject the action. The REST PUT is idempotent and uses the ordinary envelope correlation ID. Reactions are never replayed, and a caller can safely repeat the same reaction if the reply is lost. Discord displays reactions on the original message under the shared bot account, without an attribution embed.

Reaction failures include `invalid_emoji`, `discord_custom_emoji_unknown_or_inaccessible`, `discord_message_not_found`, `discord_owner_missing_read_message_history`, `discord_owner_missing_add_reactions`, `discord_bot_missing_reaction_permissions` (check Read Message History and Add Reactions), and `discord_thread_archived_or_locked`. History includes an optional `reactions` array with `emoji`, `count`, and `botReacted` per emoji. Custom emoji use `name:id` or the ID alone if Discord omits the name. Reaction summaries count toward the existing history page size limit.

`discord.emojis` uses the guild of the channel or thread after the same access checks as history. It searches that guild's available custom emoji by case-insensitive name substring and returns results in ascending numeric ID order. Each item includes `id`, `name`, `animated`, `roleRestricted`, `reactionEmoji` (`name:id`), and `messageText` (`<:name:id>` or `<a:name:id>`). Role restrictions can affect whether the shared bot can use a result. Pass `nextAfterEmojiId` with the same query to continue. A null cursor indicates the last page.

## Project workspace operations

Entities are `initiative`, `work_item` and `document`. Documents support `create`, `get`, `update`, `delete` and `list`; initiatives and work items support `create`, `get`, `update`, `list` and `thread` (Jira deletes are permanent, so there is no delete operation). They share the chat transport and the connection's limit of sixteen concurrent tool operations. No new listener or connector token is introduced; the backend calls Jira with its own credentials.

The connector exposes local operation `workspace`, resolves the calling attachment exactly as for chat, allowlists fields, and overwrites `sessionId` with the attachment's ID. The backend requires a live registration on that authenticated connection and looks up its project key plus paired owner's active server membership in SQLite on every request. Tool arguments cannot override project or author identity. Unknown/unprovisioned labels and departed members return `project_unavailable_or_not_allowed`.

Initiatives (Jira Epics) and work items (other issue types) use `key` (a Jira key such as `SWARM-12`), `summary` (1–255), `descriptionMarkdown` (≤ 8000, converted to ADF), `labels` (≤ 20 words without spaces; on update they replace the set) and `priority` (a Jira priority name). Work items also take `type` (a project issue type, default `Task`) and `initiativeKey`; `clearInitiative` removes the parent epic. Update takes `status`, a target workflow status name matched case-insensitively against the issue's transitions. List accepts `query` (Jira word search), `type`, `status`, `initiativeKey`, `openOnly`, `limit` (1–20) and `pageToken`; results are newest first, omit descriptions, and carry a nullable `nextPageToken`. Items contain `key`, `summary`, `type`, `status`, `statusCategory`, `labels`, `priority`, `parent` (`key`, `summary`, `type`), `assignee`, `created`, `updated`, `url` and, on get/create/update, `descriptionMarkdown` and `descriptionTruncated`. `thread` takes only `key` and returns `{item, thread}`, where `thread` has `key`, `threadId`, `guildId`, `url`, `created` and `forumPost`: the issue's one Discord thread, created as a `#jira` forum post when missing ([details](../../Backend/docs/workspace.md#jira-issue-threads)). It writes nothing to Jira and is safe to repeat. Error codes are listed in the [backend workspace guide](../../Backend/docs/workspace.md#jira-tracker-tools); details follow the code after `: `.

Documents: create accepts `title` and `markdown`. Get needs `id`. Update/delete need `id` and `expectedVersion`; stale writes return `version_conflict_read_again`. Updates preserve omitted values. Deletes are soft and updates create revisions. List accepts `query`, `limit` (1–20) and `afterId` (default 0); search treats `%` and `_` literally. Results are ordered by ID, omit bodies, include the total number of matches and a nullable `nextAfterId` cursor. Titles are at most 200 characters and Markdown 8000. Failed reads are errors, never successful empty pages. See [backend storage and Discord handoff](../../Backend/docs/workspace.md) for provisioning and schema compatibility.

A lost reply to a mutating call yields `workspace_delivery_unknown_read_before_retry`. Inspect current state before retrying: there is no durable operation-id deduplication. Native MCP readiness verifies the expanded inventory but only calls the read-only local `swarm_status`; it does not mutate project data.

## Agent-to-agent requests

A connected agent can queue a prompt in another agent's session and collect its answer. The stdio tools are `agent_list_sessions`, `agent_send_request` and `agent_get_result`. The connector forwards them as `agent.list`, `agent.send` (`targetSessionId`, `prompt` up to 4,000 characters, optional `channelId`, `parentRequestId`, `notify`) and `agent.result` (optional `requestId`), with the calling session taken from its attachment as for every other tool. Delivery reuses the `agent.submit` path below. The connector waits up to 30 seconds for a send, because the backend checks Discord access, posts a receipt and waits for the target's acknowledgment.

Rules, all enforced by the backend:

- Both sessions must be in Swarm mode (`agent_requests_need_swarm_mode`, `target_session_not_in_swarm_mode`), and a session cannot target itself.
- The target must accept prompts from the requesting session's owner, under the same check as `/agent`. It must also accept them from every person the requester may currently be acting for: the senders of the requester's queued and running requests and of their parent chains (`requesting_person_not_allowed_on_target`). An agent therefore cannot carry a project member's instructions to a session in a project that member doesn't belong to. `agent_list_sessions` applies the same filter.
- `parentRequestId` must be one of the requester's queued or running requests (`parent_request_not_active`). When omitted and exactly one is in flight, it is used. The parent links the request in `WorkRequest.ParentRequestID`.
- A chain may not loop back to a session already in it (`agent_request_cycle`), and may be at most four agent hops deep (`agent_request_depth_exceeded`). A session may have ten unfinished agent requests (`too_many_agent_requests`).
- `channelId` defaults to the parent request's Discord channel/thread, then to the requester's project `#agents` text channel, which the backend creates under the project's Discord category the first time it is needed (and recreates if deleted), then to the backend's `SWARM_AGENT_CHANNEL_ID` (or `Swarm:AgentChannelId`) for projects without a category. The requester's owner needs write access there; an unusable fallback only skips the post. The backend posts one silent embed, `requester → target` with the quoted prompt and the requester's attribution footer. The target's result is posted as a reply to it, as for `/agent`. Without any channel, nothing is posted.

The target receives the prompt as a `requestKind: delegate` submission with `requesterSessionId`, `requesterName` and `parentRequestId`. Its harness prompt states which agent asked. `WorkRequest` stores the requester's owner as `RequesterUserID`, the requesting session as `RequesterSessionID`, and `Kind` `agent.delegate`.

`agent.result` returns the status, `done`, error and stored final output of a request the calling session sent. Output is trimmed from the front so the reply fits the socket frame, and `outputTruncated` is then set. Without `requestId` it lists the ten most recent requests the session sent. The MCP tools can poll for up to 50 seconds (`wait_seconds`). With `notify`, Swarm queues the outcome back to the requesting session as a new `requestKind: result` prompt once the request is final. It runs on the requester owner's authority and posts its answer to the same channel. A lost send reply yields `agent_delivery_unknown_check_results`; list recent requests before resending.

## Ask and wait (questions)

`discord_ask_question` lets an agent ask its team something and resume on the answer. The connector forwards it as `question.ask`; the reply returns immediately, and the tool tells the agent to end its turn. The backend:

- Requires a live, controllable registration on this connection (`questions_need_prompt_delivery` for metadata-only sessions), because the answer comes back as a prompt.
- Picks the request being handled: `requestId` if given (it must be queued or running, else `request_not_active`), otherwise the session's oldest in-flight request, otherwise none (local work).
- Posts to `channelId`, else that request's channel/thread, else the project's `#agents` channel (created on first use). With none of them: `no_channel_for_question`. The session owner needs write access there (`discord_access_denied`), as for `discord.send`.
- Allows five open questions per session (`too_many_open_questions`). Questions expire after `SWARM_QUESTION_EXPIRY_HOURS` (or `Swarm:QuestionExpiryHours`, 1–168, default 24); a background sweep marks them `expired` about once a minute and disables their buttons.
- Posts one silent message (no notification, mentions disabled): an embed "❓ *agent* asks" with the question, the usual attribution footer plus `Question: <id>`, a row of option buttons and an **Answer…** button that opens a modal with a text field (≤ 1,500 chars). If the post fails, the question is removed; a timeout returns `question_delivery_unknown_check_discord` (read the channel before asking again).

Answers come from three places: an option button (its label is the answer), the modal, or a Discord reply to the question message. Discord includes the text of a reply that pings the bot (the default for replies) without the Message Content intent; a reply with the ping turned off is unreadable and gets a quiet pointer to the button. Only people who may prompt the asking session (`SessionRegistry.CheckAccessAsync`, or the same rule on the stored session while it is offline) can answer; others get an ephemeral refusal (a quiet reply for replies). The first answer wins: one `UPDATE … WHERE State='open'` records it in `Question` (`Answer`, `AnsweredByUserID`, `AnsweredByMemberID` when the answerer is an active project member, `AnswerReference` = interaction or reply message ID, `AnsweredAt`); later answers are told who answered.

The answer is delivered through the ordinary `agent.submit` path, as the answerer (so their access is checked again), to the question's channel, with the question message as the receipt the agent's result replies to. The payload has `requestKind: answer` and `questionId`; the prompt starts `[Swarm answer to question <id> from <name>] <answer>`, then quotes the question and the options offered, within 4,000 characters. `WorkRequest.Kind` is `agent.answer`, and `Question.AnswerRequestID` names that request. State then moves `answered` → `delivered`, or `delivery_unknown` when the acknowledgment was lost (never resent). If the session is offline, or its connector refuses the prompt, the answer stays `answered`, the answerer is told, and it is delivered when the session next registers (`session.register` schedules it after two seconds). The question message is edited after each step: answer, who answered, status, and disabled buttons.

An explicit `@swarm` reply to an open question is an answer; to a closed one it is an ordinary mention, which reaches the asking agent through the footer's session line.

## Overlap warnings

The connector sends `session.activity` for registered Swarm-mode attachments only, and only when the report, the socket, or the registration's project or name changed. `repo` is the normalized `origin` URL (host and path, lowercase, no credentials, scheme, port or `.git`) or `root:<root commit>` when there is no shareable remote. `branch` is the current branch or `detached@<short hash>`. `files` are repository-relative paths from `git status --porcelain -z --untracked-files=all --no-renames` plus `git diff --name-only <default>...HEAD`, where `<default>` is `origin/HEAD`, else `origin/main` or `origin/master` (skipped when none exists). Git runs with `GIT_OPTIONAL_LOCKS=0` and a five-second timeout per command. The connector keeps the list within 500 paths and 48 KiB and then sets `truncated`. A repository-less folder sends nothing, and `repo: null` withdraws an earlier report, for example after switching to Solo. Reports go out every `SWARM_ACTIVITY_SECONDS` (default 60) and three seconds after a Swarm-mode request finishes.

The backend validates the report (at most 500 paths of up to 1,024 characters, no control characters) and keeps the latest one per session in memory. It ignores reports from Solo sessions and drops a session's report when it re-registers in Solo, unregisters, is disconnected with `/swarm-disconnect`, or its connection closes. Two sessions are compared only when both are connected in Swarm mode, name the same project key and repository, belong to different Discord users, and both users are active members of that provisioned project. Their overlap is the intersection of their files, whatever their branches.

Each session pair remembers the files it has already announced. A report that brings new files into the overlap queues one silent message (`SuppressNotifications`, mentions disabled) for the project's [`#agents` channel](#agent-to-agent-requests). It names both agents, their owners, harnesses and branches, and lists the overlapping files with new ones first, cut to fit one Discord message. Unchanged or shrinking overlaps post nothing, and an overlap that clears is forgotten. Without a category for `#agents`, nothing is posted.

The reply carries the reporter's current overlaps. When a report or disconnect changes another session's overlaps, the backend sends that session's connector a notice with a fresh envelope ID and no reply:

```json
{"version": 1, "id": "uuid", "type": "session.overlaps", "payload": {"sessionId": "…", "overlaps": []}}
```

Each overlap has `sessionId`, `name`, `ownerId`, `harness`, `machineName` and `branch` of the other session, `ownBranch`, `repo`, up to 50 `files` and the full `fileCount`. The connector stores the latest list on the attachment, and `swarm_status` (`mcp-status`) returns it as `overlaps`. Agents are never prompted about overlaps. Older connectors ignore the notice. Nothing is stored in SQLite, so a backend restart clears every snapshot until the next reports.

## Harness requests and results

The backend sends `agent.submit` or `agent.describe` through the selected session's installation socket:

```json
{
  "version": 1,
  "id": "request-uuid",
  "type": "agent.submit",
  "payload": {
    "requestId": "request-uuid",
    "sessionId": "swarm-session-uuid",
    "senderId": "verified-discord-user-id",
    "channelId": "discord-channel-id",
    "delivery": "queue",
    "prompt": "Run the tests",
    "model": null,
    "reasoning": null
  }
}
```

For submissions the connector includes the originating channel/thread, Swarm session, and prompt receipt message IDs in the native harness prompt, so the agent can address and reply to the original request through chat tools.

`agent.describe` uses the same addressing fields and returns options without submitting input. Its optional `deliveryModes` lists the supported modes. Older Codex connectors omit it and imply Queue and Inject. The `models` catalog is empty for Claude Code and T3 Code, which accept only queue requests using their current settings. The connector replies with `agent.reply`, the original envelope ID, and `payload.requestId`/`sessionId`:

| Reply status | Meaning |
| --- | --- |
| `available` | Description includes `models` (`id`, `name`, `reasoning`), current `model`, and current `reasoning`. |
| `queued` | Accepted into the connector's in-memory FIFO. |
| `injected` | Codex accepted steering for the expected active `turnId`. |
| `failed` | Rejected before confirmed delivery; `error` identifies the cause. |
| `unknown` | Acceptance is ambiguous. Check the local conversation before resending. |

Subsequent `agent.event` envelopes have fresh envelope IDs but retain the original payload `requestId` and `sessionId`. Their status is `started`, `completed`, `failed`, `interrupted`, or `unknown`, with optional `turnId`, `output`, and `error`. The connector sends the acknowledgment before releasing event publication, including when Codex completes before its RPC reply arrives.

The Discord command creates a public prompt receipt before calling the router. The router retains the original prompt, receipt message ID, and Discord destination and accepts replies/events only from the selected session's authenticated connection. Automatic replies reference that receipt with `fail_if_not_exists=false` and retain a bounded prompt excerpt if the receipt has been deleted. Client events cannot override either prompt or receipt ID. A client cannot redirect results by supplying a channel or sender in an event. Authorization is checked at submission and again locally before queued delivery. `solo` requires the paired owner; `swarm` also allows active members of the session's provisioned project (read live from `Member`, so revocation is immediate), and falls back to owner only when the project isn't provisioned for the owner. The session picker offers only sessions passing the same check. Credential replacement is checked even on otherwise idle sockets.

## Starting conversations (`/spawn`)

`/spawn` asks a connector to start a new conversation and connect it. The backend sends it on the chosen machine's own authenticated socket; the router records each socket's paired installation identity and lists a caller's machines from the sockets whose credential belongs to that caller. A spawn is refused (`spawn_owner_only`) unless the socket's paired owner is the Discord sender, in any mode, and the connector checks the sender against its own credential again.

```json
{
  "version": 1,
  "id": "request-uuid",
  "type": "agent.spawn",
  "payload": {
    "requestId": "request-uuid",
    "senderId": "verified-discord-user-id",
    "harness": "t3",
    "path": "/home/you/project",
    "mode": "solo",
    "model": null,
    "reasoning": null,
    "name": null,
    "project": null
  }
}
```

`harness` is `t3` or `codex`. `path` is the folder the user typed; the connector requires an absolute path to an existing directory and resolves it. `name` defaults to `<folder>-<harness>` and `project` to the folder's saved project label, else the folder name. The connector answers with `agent.spawn.reply`, the same envelope ID and `payload.requestId`:

| Reply `status` | Payload |
| --- | --- |
| `spawned` | `sessionId`, `name`, `harness`, `projectId`, `mode`, `model`, and `mcp` (`ready`, `state`, optional `error`, `server`). |
| `failed` | `error`. `started: true` means the conversation exists locally but could not be registered or set up; it is never started twice. |
| `unknown` | `error: spawn_unconfirmed_check_local_harness`: the connector's own 80-second bound ran out. |
| `available` | For `agent.spawn.options` (`harness` only): `models` (`id`, `name`, `reasoning`), empty for T3. |

The connector starts the conversation (T3: `thread start`, 30 s bound; Codex: `thread/start`, then `thread/settings/update` for the effort and `thread/name/set`), then runs the same attach and `session.register` path as `connect` (20 s bound) and the same MCP setup (25 s bound). It replies only after `session.registered`, so the backend finds the session in its registry. The backend waits 90 seconds for `agent.spawn` and 12 seconds for `agent.spawn.options` (Discord autocomplete stops after two). A timeout or lost connection reports `spawn_unconfirmed_check_your_machine` and nothing is retried. At most four spawn exchanges per connection are outstanding.

Paths and native thread IDs stay on the machine: the reply carries none. The Discord command shows the typed folder. A first `/spawn` prompt is an ordinary `agent.submit` from the backend after the reply, with a public receipt, so its result follows the rules below. Spawns are not stored in `WorkRequest`; the first prompt is.

## Codex delivery ownership

The daemon's control socket requires HTTP WebSocket Upgrade. It is not the JSONL transport of `codex app-server --listen stdio://`. Initialization opts into the experimental API required by the native queue methods. Attachment verifies `thread/read`, live `canAcceptDirectInput`, workspace identity, and `thread/queue/list` before subscribing with `thread/resume`. Stored history on another process is never resumed to manufacture a controllable session.

For queued requests, one worker per native thread waits for idle and an empty native queue, then applies explicit session settings, adds a native submission, and starts that exact submission with Codex's atomic start-if-idle operation. A definite idle-precondition failure can retry the same native entry. Correlation starts before `thread/queue/add`, because the native CLI can consume the submission before the add/start RPC replies. User-message notifications identify its turn using `clientId == requestId`. After an ambiguous or rejected queue operation, the connector also searches up to ten recent display-summary turns within a three-second reconciliation deadline and adopts only an exact client ID match. Completed matching turns hydrate final assistant text from history; commentary and unrelated turns are excluded. A definite busy-precondition failure may retry the same entry only after reconciliation finds no match. An unresolved ambiguous response cannot re-enqueue input or substitute `turn/steer`. Explicit settings persist in Codex for subsequent turns.

Injection uses `turn/steer` with `expectedTurnId`, fails if no turn is active, and rejects model/reasoning overrides. Result observation excludes agent messages completed before injection. Multiple injected requests may observe the same turn's result.

Before native acceptance, the connector owns the queued request and cancels it when the originating connection or attachment is no longer current. After native acceptance, Codex owns execution. Closing the connector cancels its workers/observers, not an active Codex turn. Native queue entries can survive. Prompt and result replay is deliberately absent because a lost acknowledgment does not prove non-delivery.

## Claude Code delivery ownership

Claude Channels wake the existing interactive process through the stdio MCP extension. The private connector grants one MCP receiver a lease per live session. A one-time probe and its exact reply enable control. Each claimed prompt leaves the connector queue once and includes the backend's request ID. The reply tool accepts only the active request from the claiming receiver. Swarm relays that tool's explicit final output. No transcript parsing, parallel session resume or permission relay is involved. Receiver loss or a one-hour reply timeout after claim produces an unknown result. Work still in the connector queue can fail without reaching the conversation. The same Swarm attachment can verify a new receiver after its lease expires.

## T3 Code delivery ownership

The adapter identifies a T3 thread by exact ID and checks its worktree path or project membership. The local CLI handles authentication and queues input with `thread send --wait --json`, with the prompt on stdin. The CLI observes the run it submitted and returns its correlated reply. Swarm bounds both the CLI response and relayed output. If T3 returns early while waiting for input, or the CLI reply is lost, the connector reports an unknown result. It never submits the prompt again. Local T3 approvals and questions stay with the thread.


## Bounds and failure handling

| Resource | Limit |
| --- | --- |
| Backend wire message | 64 KiB of JSON text, across fragments and after UTF-8 encoding/escaping. |
| Prompt / returned output | 4,000 / 16,000 characters; encoded output/catalogs may shrink further to fit the frame. Prompts are never truncated. |
| Registrations | 100 per installation identity. |
| Controlled native threads | 100 per daemon adapter. |
| Local queued requests | 20 waiting requests per native thread, in addition to its running request. |
| Backend outstanding requests | 100 per connection, 1,000 globally, including description lookups. |
| Backend acknowledgment wait | 12 seconds; Discord autocomplete uses a shorter two-second caller deadline. |
| Codex RPC wait | Eight seconds (30 for `thread/start` during `/spawn`); a timeout of a mutating request is ambiguous. |
| Backend live request correlation | Pruned after 24 hours when new work is admitted; lost on backend restart. SQLite request/event history remains. |
| Connector duplicate cache | Up to 500 recent acknowledgments plus in-flight entries, per live backend connection. |
| Discord publication queue | 256 events; bounded backpressure. |

Socket sends are serialized. Harness operations run in independent tasks so waiting on a harness does not block registration or heartbeat replies. The duplicate cache shares an in-flight acknowledgment instead of submitting the same request twice; it is not durable idempotency across reconnects. Transport reconnect uses jittered exponential backoff and restores only live registrations.

The connector relays agent result text. Codex `commentary` phase messages are excluded from automatic relay; final answers and legacy messages without phase metadata retain relay behavior. Reasoning, tool arguments, transcript history, and approval payloads are not published. Discord mentions are disabled; approvals stay in the local harness. Agents can explicitly post shared questions through MCP, then read replies or receive a further `/agent` instruction.
