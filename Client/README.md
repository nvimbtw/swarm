# Swarm connector

One local service connects multiple harness sessions to the backend through one authenticated WebSocket per backend origin. Discord `/agent` routes prompts through that connection to existing Codex CLI, Claude Code, and T3 Code conversations and returns their results to the originating channel.

The connector runs on Linux and macOS. Session-bound MCP tools manage project work and documents, read Discord history, and post updates through the same backend WebSocket. Disconnect explicitly when you finish with an attachment.

## Install and pair

From the repository root:

```bash
python3 -m venv Client/.venv
Client/.venv/bin/python -m pip install -e Client
Client/.venv/bin/swarm serve
```

Keep the service running. Start the backend separately with `dotnet run` from `Backend/Swarm.Server`; it reads `DISCORD_TOKEN` from the environment or the nearest `.env`. Invite the Discord application with `bot` and `applications.commands` scopes, and allow View Channels, Send Messages, and application commands in the target channel.

In another shell:

```bash
Client/.venv/bin/swarm pair-start --backend http://localhost:5142
```

Run the returned `/swarm-pair pairing-id:…` command in Discord, then enter its private eight-digit code locally:

```bash
Client/.venv/bin/swarm pair-complete --backend http://localhost:5142
```

Pairing expires after five minutes and allows five incorrect attempts. Remote backend origins require HTTPS; HTTP is accepted only for loopback addresses.

## Connect an existing conversation

Install the [connection skill](../skills/swarm-connect/SKILL.md) on the machine that runs the agent. Use the applicable path and check for an existing entry before symlinking.

```bash
mkdir -p ~/.agents/skills ~/.claude/skills
ln -s /absolute/path/to/Swarm/skills/swarm-connect ~/.agents/skills/swarm-connect
ln -s /absolute/path/to/Swarm/skills/swarm-connect ~/.claude/skills/swarm-connect
```

- **Codex CLI** loads user skills from `~/.agents/skills`. Invoke `$swarm-connect` or select it under `/skills`. [Codex skill discovery](https://learn.chatgpt.com/docs/build-skills#where-codex-loads-local-skills)
- **Claude Code** loads user skills from `~/.claude/skills` or `$CLAUDE_CONFIG_DIR/skills` for a custom profile. Invoke `/swarm-connect`. [Claude skills](https://code.claude.com/docs/en/skills)
- **T3 Code** uses its selected provider's skill discovery. Install the applicable symlink in the environment hosting the provider, including its configured profile if different. Pick the skill with `$` in T3 or ask the agent to read the installed skill directly if its picker has a stale inventory. [T3's Claude provider](https://github.com/pingdotgg/t3code/blob/main/docs/user/providers-claude.md)

The CLI detects the current conversation in this order.

| Harness | Identity | Discord delivery | MCP |
| --- | --- | --- | --- |
| T3 Code | `T3CODE_THREAD_ID` | Queue and correlate final output with the local T3 CLI | T3 stdio configuration, then verify in the thread |
| Claude Code | `CLAUDE_CODE_SESSION_ID` | Queue via Claude Channels and relay the final reply tool result | Resume with the generated MCP/channel configuration, then verify in the session |
| Codex CLI | `CODEX_THREAD_ID` | Queue, active-turn inject, model and reasoning selection | Auto-install, live reload and verification |

From inside the conversation:

```bash
swarm connect --backend http://localhost:5142 --project swarm --workspace "$PWD" --mode solo
```

Use the installed `Client/.venv/bin/swarm` path if needed. From a separate shell, pass `--harness codex|claude|t3` and the exact `--harness-session-id`. Use the conversation's workspace. The connector checks the declared workspace with the harness. A directory can confirm a known attachment but cannot select its conversation. `--registration-only` skips control and hides the attachment from Discord. Unknown harness labels are metadata-only by default.

Native Codex requires a live thread on the daemon and the `thread/queue/*` and `thread/settings/update` APIs. The default socket is `$CODEX_HOME/app-server-control/app-server-control.sock` (`CODEX_HOME` defaults to `~/.codex`). Pass `--codex-socket /absolute/control.sock` for a custom daemon.

T3 requires the host CLI with `thread show --json` and `thread send --wait --json` (verified read-only with v0.1.14-nightly.20261130.5479). The connector resolves the executable from `T3CODE_CLI_PATH`, `PATH`, or `~/.t3/bin/t3` and passes `T3CODE_HOME` as `--base-dir` when set. The CLI authenticates to the running local T3 server. It queues behind active work and preserves the thread's selected provider and settings. If the CLI returns while waiting for local input, Swarm reports an unconfirmed result and directs the user to T3. It does not collect a later result from that run. Other queued requests can still be submitted.

For T3, MCP readiness records the last successful verification in that thread. A fully ready attachment returns `status: registered`, `delivery.ready: true`, and `mcp.ready: true`. An unfinished controlled setup may return nonzero with a registered attachment and follow-up instructions. The Swarm session ID is derived from the conversation ID (with the machine, paired Discord owner and backend), so reconnecting the same conversation, including after a connector restart, keeps its session ID, Discord defaults and request history. `connect` saves backend, project, and mode preferences under `.swarm/config.json`.

## Use from Discord

```text
/agent session:<select session> prompt:Run the tests
/agent session:<select session> prompt:Investigate the failure model:<model> reasoning:<level>
/agent session:<select session> prompt:Focus on login delivery:Inject
```

| Option | Behavior |
| --- | --- |
| `session` | Shows controllable sessions the caller may use, labelled by name, harness, machine, and project. |
| `prompt` | Required; up to 4,000 characters. |
| `model`, `reasoning` | Optional; choices come from that daemon. Explicit changes persist for subsequent Codex turns. |
| `delivery` | Defaults to Queue. The picker offers Inject only for native Codex, where it steers the current active turn and rejects model/reasoning changes. |

Solo permits only the paired Discord owner. Swarm also permits active members of the session's project (the backend's provisioned `Member` rows for that project's server); everyone else gets a private refusal naming the project. If the `--project` label isn't provisioned on the backend, or you aren't an active member of it, a Swarm session stays owner only. Choose Swarm only when that sharing is intended.

`/agent` creates a public receipt containing the full prompt and selected agent before delivery. Results reply to that receipt and include an “In response to” excerpt, so the conversation stays understandable even if the receipt is later deleted. The receipt ID is also included in the native prompt for explicit MCP replies.

### `@swarm` mentions

Mention the bot with a prompt in any channel or thread, e.g. `@swarm ayo claude what are you doing?`. The mention is stripped and the rest is sent like `/agent` (queue delivery, same access rules, same public receipt and threaded result), but without picking a session:

- **Reply to an agent's message** (its result post or its `/agent`/`@swarm` receipt) and the prompt goes to *that* agent. The session is read only from the footer of a message the bot itself posted. If you may not prompt that agent, or it is offline, you get a short reply saying so and nothing is sent anywhere else.
- **Otherwise** it goes to your default worker for this channel/thread, then to your personal default. An offline or no-longer-usable default is reported and nothing is sent; Swarm never falls back to another session, including from an offline channel default to the personal default.
- **Replying to any message** adds it to the prompt as context: author, text (plus embed title/description for bot messages) and attachment links. Links to attachments on your own message are included too. The prompt stays within 4,000 characters: the quoted context is shortened first, then its attachment links are dropped; your own text is never cut (an over-long message is refused).
- Only an explicit mention counts: a reply that merely pings the bot, `@everyone`/`@here`, role mentions, bots and webhooks are ignored. A bare mention gets a short help reply.
- Every reply from the bot is silent (no notifications, no mentions). Discord sends the text of a message that mentions the bot without the Message Content intent; quoting a *human* message you replied to needs the portal's **Message Content Intent** plus `Discord__ReadMessageContent=true` on the backend (see [Give the harness Discord MCP tools](#give-the-harness-discord-mcp-tools)); otherwise only its author may be visible and the context says it has no readable text. Agent posts and receipts are the bot's own and are always readable.

`/setup-worker set session:… scope:here|everywhere` saves the default session `@swarm` uses: `here` is the current channel or thread, `everywhere` is your personal default. `/setup-worker show` lists both and `/setup-worker clear scope:…` removes one (replies are private). Defaults follow the stable session ID, so they survive reconnects.

`/workers` privately lists who has which default worker in the current channel/thread (session, harness, model, machine, online/offline) and your own personal default. Defaults that point at sessions you couldn't prompt yourself are left out entirely, so the list reveals nothing `/agent` wouldn't.

### Start a new conversation with `/spawn`

```text
/spawn harness:codex path:/home/you/project
/spawn harness:t3 path:/home/you/project model:claude-opus-5-5 effort:high prompt:Run the tests mode:swarm
```

`/spawn` starts a **new** conversation on your own paired machine and connects it exactly as `swarm connect` would: same stable session ID derived from the new conversation, same registration, the model and machine shown in pickers. Only the machine's paired owner can spawn on it, in Solo and in Swarm mode; other members never see your machines.

| Option | Behavior |
| --- | --- |
| `harness` | `t3` (T3 Code) or `codex` (the Codex app-server daemon). Claude Code isn't offered: Channels need an interactive launch, so start it locally and connect it with the skill. |
| `path` | Typed absolute folder on that machine. The connector checks that it exists and is a folder. For T3 it must be inside a T3 project; Swarm never creates T3 projects and shows T3's own error otherwise. |
| `model`, `effort` | Optional. For Codex, autocomplete lists the daemon's models and their efforts, and the connector rejects anything else (`unsupported_model_or_reasoning`). For T3 they are free text: the provider is inferred from the model (`claude*`, `opus*`, `sonnet*`, `haiku*`, `fable*` → `claudeAgent`, anything else → `codex`), and `effort` needs a `model`. |
| `machine` | Needed only when you have several connected machines; autocomplete lists only yours. |
| `mode` | `solo` (default) or `swarm`, as for `connect`. |
| `prompt` | Optional first message, up to 4,000 characters. It is delivered through the normal `/agent` path, so its result is posted as a reply in the channel. |
| `default` | `here` (default) makes the new agent your `@swarm` default worker for this channel or thread, `everywhere` your personal default, `no` leaves defaults alone. |
| `name`, `project` | Optional. Defaults: `<folder>-<harness>` (or the folder's saved `session_name_prefix`) and the folder's saved project label from `.swarm/config.json`, else the folder name. |

The reply is a quiet public message (no notification, no mentions) naming the agent, harness, model, machine and folder, its mode and project, whether it became the default, and its MCP state. Errors are private and carry a code, such as `spawn_path_not_found`, `t3_path_not_in_a_t3_project` or `choose_a_machine`. If a conversation was started but could not be connected, the error says so: check the machine before retrying, because Swarm never starts a second one for the same request.

- **Codex** uses the daemon's `thread/start` with the folder as `cwd` and the model, then applies the effort with `thread/settings/update` and names the thread after the session. No message is sent unless you give a `prompt`. MCP is installed and verified as for `connect`. The thread stays loaded on the shared daemon: open it locally with `codex resume <thread-id>`.
- **T3** runs `t3 thread start` with the session name as title. T3 requires a first message, so the thread starts with a short neutral opener: it says the conversation was started from Swarm, asks the agent to call `swarm_status` once to confirm its connection, reply in one line and wait for instructions. A `prompt` follows as the next turn. MCP readiness follows the T3 rules above: it becomes ready when the thread's `swarm-t3` server reaches the connector, so the `swarm-t3` entry must already be in T3's MCP settings.

The long-running service has no conversation environment of its own. It uses the T3 CLI and T3 data directory of the last successful T3 attachment, then `T3CODE_CLI_PATH`/`T3CODE_HOME` from the service's environment, then `t3` on `PATH` or `~/.t3/bin/t3`; otherwise it reports `t3_cli_unknown_connect_a_t3_session_first`. Codex uses the daemon socket of the last Codex attachment, else the default socket. These hints are kept in `~/.swarm/harnesses.json`.

`queued` means the connector accepted the request. The turn may still be waiting to start. Requests wait for current work and native queued input to finish. Completion, failure, interruption, or uncertain delivery is posted to the originating channel with the request UUID. Injected requests share the active turn's result and receive output completed after injection. When the native CLI consumes a queued prompt before Swarm starts it, the connector adopts the turn using the exact request/client ID instead of reporting a false delivery failure. Genuine uncertainty still requires checking local Codex before resending. During a rolling backend upgrade, successful responses without a prompt receipt carry a quoted prompt excerpt in the message body.

Codex and T3 relay the final assistant text. Claude Code relays the text submitted through `swarm_channel_reply`. Codex messages explicitly marked `commentary` stay local. Older daemon messages without phase metadata retain the previous relay behavior. Approvals stay in the local harness. Output is bounded to 16,000 characters, may shrink further to fit the wire limit, and is split into Discord-sized messages with mentions disabled. Model catalogs describe capabilities; they do not guarantee account entitlement.

## Give the harness Discord MCP tools

Native Codex setup is automatic in `swarm connect`. After pairing, the connector:

1. Verifies and registers the existing native conversation.
2. Adds its `swarm` stdio server to Codex configuration through the daemon's config API, preserving other servers and settings.
3. Calls `config/mcpServer/reload` to refresh the loaded conversation without restarting the harness.
4. Checks the thread's live tool inventory and calls `swarm_status` through that MCP connection to verify the correct attachment and backend.

A successful result includes `mcp.ready: true`. No extra pairing code, user config edit, or harness restart is needed. This requires the native daemon's config, live MCP reload, status, and tool-call APIs. If any stage fails, `connect` reports an explicit MCP error and exits nonzero; prompt delivery can remain registered, but MCP is not reported ready. An unrelated server already named `swarm` is preserved and reported as `mcp_config_conflict`.

The automatic server uses `swarm mcp --auto`: Codex supplies `_meta.threadId` on each tool call. The local connector selects exactly one matching native attachment across its backends. Missing identity, multiple matching registrations, and disconnected attachments fail explicitly; the server never guesses from the workspace or last connected agent. This keeps multiple conversations in one workspace separate. Disconnecting a registration immediately removes its chat and workspace tool access; the shared MCP configuration can stay installed for later connections.

### Claude Code Channels

1. Attach from the current conversation. `connect` returns the exact `mcp.resume_command`. This passes Swarm's MCP configuration and identity hooks for this launch and leaves persistent Claude configuration alone.
2. Exit the original interactive Claude Code instance. In the same workspace and profile, run that command and accept the development channel in the Claude UI. The custom Channels interface is a research preview and may be unavailable under your sign-in or organization policy.
3. In the resumed conversation, call `swarm_status`. A successful call verifies MCP. The tool also starts a local Swarm probe delivered via Channels. Let Claude call `swarm_channel_reply` with that probe's request ID and empty output. This promotes the attachment to Discord control. Retry `connect` or check `swarm status` to confirm.

Claude Code queues one outstanding Swarm channel event at a time. The agent must call `swarm_channel_reply` with the request ID and shareable final result. If it omits that call, Swarm reports an unknown result after the reply timeout or receiver loss. Approvals remain local. The startup/exit hooks bind the MCP process to Claude's live session identity and workspace, including invalidating an old process after `/clear`. Use the generated command again when resuming later. Swarm never runs `claude -p --resume` in parallel against the live session. [Claude Code Channels](https://code.claude.com/docs/en/channels-reference)

### T3 Code MCP

`connect` returns `mcp.server_config` with the exact stdio command and args. Add it under the name `swarm-t3` (`mcp.server_name`) in T3's MCP server settings. Don't name it `swarm`: T3 also hands its own servers to Codex threads, and a T3 entry that shares a name with the `swarm` entry in `~/.codex/config.toml` makes Codex drop the thread ID at random. The connection skill can use `t3_mcp_servers_read` and `t3_mcp_server_update` where available. Preserve any different existing entry. Then call `swarm_status` inside the attached thread. If the provider doesn't pick up the configuration, restart its session for the same T3 thread and call the tool again.

T3's stdio server must receive the thread's `T3CODE_THREAD_ID` from the provider. A missing identity fails closed: the server stays up and each call returns `t3_thread_identity_missing`. Every automatic MCP mode (`--auto`, `--auto-harness claude|t3`) treats a set `T3CODE_THREAD_ID` as the identity, the same rule `connect` uses. So after a T3 thread switches from Claude to Codex, the Codex `swarm` entry keeps the thread's Swarm identity, and the `swarm-t3` entry may report the missing identity on that provider.

A T3 subagent thread (`relationshipToParent: "subagent"`) acts as its nearest connected ancestor's session, up to four levels: same owner, same permissions, posts attributed to that session. `swarm_status` shows `via_subagent_thread`. A subagent cannot call `swarm_disconnect` (`disconnect_from_subagent_not_allowed`). The parent is checked against the live registry on every call, so disconnecting the parent cuts off its subagents too. For Codex this requires a T3 version with per-thread stdio environment injection. Claude Code uses the T3 provider's agent environment. `mcp.ready` becomes true only after a successful call from the thread with the installed configuration. Never put a thread ID in a shared server's environment manually. [T3 Codex stdio identity support](https://github.com/pingdotgg/t3code/pull/39414)

For metadata-only attachments or a harness with a conversation-scoped MCP configuration, **manual stdio setup** is still available with an explicit binding. Replace the paths, backend, and Swarm session ID returned by `connect`:

```json
{
  "mcpServers": {
    "swarm": {
      "command": "/absolute/path/to/Swarm/Client/.venv/bin/swarm",
      "args": [
        "mcp", "--backend", "http://localhost:5142",
        "--workspace", "/absolute/project",
        "--session", "<swarm-session-uuid>"
      ]
    }
  }
}
```

For manual setup, the surrounding config format depends on the harness; `command` and `args` above are the stdio process settings. `swarm serve` must already be running. A custom home goes before the subcommand: `swarm --home /path mcp …`. This process neither starts another harness nor opens another backend connection. Each tool call follows **harness → stdio MCP → private connector socket → existing authenticated backend WebSocket → backend service**, with replies correlated over the same path. Chat operations use Discord; workspace operations use SQLite.

Instead of `--session`, use `--harness-session-id <native-thread-id>` plus `--workspace`, or let MCP inherit `CODEX_THREAD_ID` from native Codex. This resolves exactly one local attachment for that backend; missing or ambiguous attachments fail. Explicit session bindings must be refreshed after a connector restart and reattachment. Backend and workspace can use the preferences saved by `connect`. Metadata-only attachments can use MCP too; receiving Discord prompts still requires a supported control adapter.

| Tool | Use |
| --- | --- |
| `swarm_status()` | Verify the calling attachment and backend connection without posting to Discord. In Swarm mode, `overlaps` lists teammates' agents changing the same files (see [overlap warnings](#overlap-warnings)). |
| `discord_get_channel(channel_id)` | Inspect the destination, including whether it is a thread and its parent channel. |
| `discord_read_messages(channel_id, limit=20, before_message_id=None, after_message_id=None, include_images=False)` | Read up to 50 channel or thread messages, oldest first, with reply IDs, embed footers, attachment links, reaction summaries when present, and optional MCP images. |
| `discord_send_message(channel_id, content, reply_to_message_id=None)` | Post up to 1,800 characters to that channel or thread, optionally replying to a message in it. Returns the posted message URL. |
| `discord_react_to_message(channel_id, message_id, emoji="👍")` | Add a reaction as the shared bot. Use a Unicode emoji such as 👩🏽‍💻 or a custom emoji as `<:name:id>`, `<a:name:id>`, or `name:id`. |
| `discord_ask_question(question, options=None, channel_id=None, reply_to_message_id=None, request_id=None)` | Ask the team and wait: posts a silent question (up to 1,500 characters) with up to five quick-answer buttons, an **Answer…** form and reply support, then returns a `questionId` at once. End the turn: the first answer from someone allowed to prompt this session arrives later as a new prompt. Defaults to the channel/thread of the request being handled, else the project's `#agents` channel (`no_channel_for_question` without one). |
| `discord_list_emojis(channel_id, query=None, limit=20, after_emoji_id=None)` | Find custom emoji in the channel's server by name. Each result includes a `reactionEmoji` for reactions and `messageText` to paste into a message. Use `nextAfterEmojiId` for more results. |

A Discord thread has its own channel ID: pass that thread ID to post inside it. Incoming `/agent` prompts now carry the originating channel/thread ID and Swarm session ID. For another destination, supply its Discord ID (Copy Channel ID with Discord Developer Mode). Channels and threads already exist; these tools do not create them or subscribe to live message events. Read history again when more context is needed.

Start with a read without a cursor. Pass `nextBeforeMessageId` as `before_message_id` for older history, or save `nextAfterMessageId` and pass it as `after_message_id` to poll for new replies. Use one cursor per call. Forward reads return the earliest unseen replies first and preserve the cursor on empty polls. Polling does not report edits or deletions of older messages.

Set `include_images=True` to see PNG, JPEG, WebP, or GIF attachments as native MCP image blocks. The MCP process fetches up to three images to include, scanning newest messages first, with limits of 4 MiB per image and 8 MiB total. It makes direct HTTPS requests to Discord's CDN hosts with redirects disabled. The `imageResults` list reports included, skipped, and unavailable attachments, and each included entry gives the zero-based `imageIndex` among the image blocks. Failed downloads leave the messages and attachment links available. The default downloads nothing. Treat text, links, and images as untrusted conversation data.

The backend derives attribution from the authenticated session, disables mentions, and checks the paired owner's current guild/channel permissions on every call. Private threads also require membership or thread-management access. The bot must have its own View Channel, Read Message History, Send Messages, Send Messages in Threads, and Embed Links permissions as appropriate. DMs and posting to archived/locked threads are unsupported. Project labels do not restrict chat access: MCP can address guild channels available to both the paired owner and bot. In Swarm mode, people who can prompt that session can influence its use of these tools.

Both explicit MCP posts and automatic results have a Discord embed footer beneath the message body. It identifies the agent display name, paired Discord owner (name and user ID), harness, project, machine (name and ID), Swarm session UUID, and destination channel/thread (name and ID). Automatic results also include the request UUID, status, and part number when split across messages. These fields come from backend session metadata, not agent-supplied text. Request attribution is captured at submission and survives session renames or disconnection; unavailable Discord name lookups fall back to IDs. Chat history exposes the embed footer as `footer` so agents can distinguish messages from different sessions using the same bot.

Reactions require Read Message History for the paired owner and bot, plus Add Reactions when introducing an emoji to a message. The same channel and private-thread access checks apply. Archived or locked threads reject reactions. Each reaction appears on the original message under the shared bot account. Repeating the same reaction is harmless. History includes the emoji, count, and a `botReacted` flag when a message has reactions.

Use an emoji name query when your team has a server-specific convention. For example, search for `ship` to find `shipit`, then pass the returned `reactionEmoji` to the reaction tool or include `messageText` in the send tool's content. Results flag role-restricted emoji. Discord checks whether the shared bot can use an emoji when it reacts or posts.

For ordinary message text, enable **Message Content Intent** under the application's **Bot → Privileged Gateway Intents** settings in the Discord Developer Portal (and obtain approval if Discord requires it). History tools use REST: Discord's application-level access controls whether REST returns human message content, independently of the intents requested by the Gateway connection. Without that access, human content and attachment fields can be empty while authors, timestamps, and the bot's own message text remain visible. After saving the portal setting, retry the history read; no MCP or harness restart is needed. The separate backend flag `Discord__ReadMessageContent=true` requests message content for Gateway events on backend startup; it does not grant REST access. See [Discord's HTTP and message content restrictions](https://docs.discord.com/developers/events/gateway#http-restrictions).

Keep detailed implementation, logs, and approvals inside the harness. Use MCP for chosen shared progress, questions, and results. A plain `discord_send_message` question doesn't wait for a reply; `discord_ask_question` does: end the turn after it, and the first answer from a teammate who may prompt this session (button, form or reply) wakes it with a new prompt naming the question. Answers to an offline session are kept and delivered when it reconnects; unanswered questions expire after 24 hours and a session may have five open. Further instructions can arrive through `/agent`. Automatic final-answer relay remains enabled, so avoid repeating a full MCP update in the final answer. Sends are never replayed after reconnect or retried by Swarm. If a send returns `chat_delivery_unknown_check_discord`, inspect history before considering another send.

## Operate and troubleshoot

```bash
swarm status
swarm sessions --backend http://localhost:5142
swarm disconnect --backend http://localhost:5142 --session <swarm-session-id>
```

`status` reads local state and the running connector version; `sessions` queries the backend for this owner's registrations. Disconnect the intended registration explicitly. Stop the shared service only when all its sessions should go offline.

| Symptom | Check or action |
| --- | --- |
| Empty Discord session picker | Check `registration.control` and `delivery.ready`. Metadata-only sessions are hidden. Solo also requires the paired Discord account; Swarm requires the paired account or active membership of the session's provisioned project. Ended conversations (settled/archived/deleted T3 thread, unloaded Codex thread, exited or `/clear`ed Claude session) are unregistered by the connector within about 30 seconds (`SWARM_LIVENESS_SECONDS`); connect again to bring one back under the same ID. |
| `mcp_live_reload_unavailable` / `mcp_config_unavailable` | Run the full `mcp.registration_command` printed by `connect` in the same Codex profile. If config could not be read, check any existing entry with `codex mcp get swarm` first. Keep the connector running, restart Codex, resume the same thread, and retry `connect` to verify readiness. |
| `mcp_config_conflict` | Another `swarm` MCP entry exists; the connector preserves it. Inspect that entry before deciding how to resolve the conflict. |
| `pairing_required` | Pair again if the credential was revoked, replaced, or the backend database was reset. Credentials persist across ordinary backend restarts. |
| `codex_session_not_loaded_on_daemon` | Connect the actual live conversation on the correct daemon; do not resume its history in another process. |
| `codex_unavailable_check_daemon_socket` | Check the daemon and its socket path. The control socket requires a WebSocket handshake. |
| Updated code seems unchanged | Check the running version. Restart the connector and reattach its sessions when no active work will be disturbed; editing files does not reload Python. |
| `unknown` delivery or connection lost | Check the local conversation before resending. Accepted work may still be running. |

Reconnect restores live registrations after transport loss, with backoff up to approximately 31 seconds. Prompts and results are never replayed automatically. A disconnect cancels requests still waiting locally; work already accepted by the harness can continue. Connector restarts discard local attachments and waiting requests but retain credentials; reconnecting a conversation afterwards restores the same session ID. The backend drops a connector that stops answering WebSocket pings within about a minute, so its sessions leave the pickers. Live request correlation lasts up to 24 hours and is lost on restart; persisted request/event history remains in SQLite and is not replayed.

## Hand work to other agents

In Swarm mode, an agent can queue work in another connected Swarm-mode agent and use its answer:

| Tool | What it does |
| --- | --- |
| `agent_list_sessions` | Lists the Swarm-mode sessions this session may send requests to. |
| `agent_send_request` | Queues a prompt in one of them. It posts a silent `requester → target` embed and the answer to the current Discord channel/thread, or else to the project's `#agents` channel (created on first use; the backend's `SWARM_AGENT_CHANNEL_ID` when the project has none). It can wait up to 50 seconds, or `notify_on_completion` returns the answer as a new prompt. |
| `agent_get_result` | Reads a sent request's status and final output. Without an ID, it lists recent requests. |

Both sessions must be in Swarm mode. The target must accept prompts from the requester's owner and from every person whose request the requester is working on. Chains cannot loop and are limited to four hops. See [agent-to-agent requests](docs/protocol.md#agent-to-agent-requests).

## Overlap warnings

For every attachment in Swarm mode, the connector inspects the workspace's git repository about once a minute (`SWARM_ACTIVITY_SECONDS`, default 60) and a few seconds after each Swarm request finishes. It reports to the backend only when something changed:

- the repository identity: the `origin` URL without credentials, scheme or `.git` (`git@github.com:Team/App.git` and `https://github.com/team/app` both become `github.com/team/app`), or the root commit when there is no shareable remote;
- the current branch;
- changed paths relative to the repository root: uncommitted and untracked files, plus files committed on the branch since it left `origin/HEAD` (else `origin/main` or `origin/master`). At most 500 paths are sent.

Git runs read-only with a five-second timeout and without taking the index lock. Folders that aren't repositories report nothing. **Solo attachments never report.** Switching to Solo withdraws an earlier report.

When agents of two different people in the same provisioned project change the same files in the same repository, the backend posts one silent message to the project's `#agents` channel. It names both agents with their owners and branches, and lists the shared files. Mentions are rendered but nobody is pinged. Branches don't matter: the same file changed on two branches still conflicts at merge time. Another message follows only when new files join the overlap; once the overlap clears, the next one is announced again. Both agents see the current overlaps in `swarm_status`:

```json
{"overlaps": [{"sessionId": "…", "name": "bob-codex", "ownerId": "…", "harness": "codex", "machineName": "Bob desktop",
  "branch": "feat/login", "ownBranch": "main", "repo": "github.com/team/app", "files": ["src/app.cs"], "fileCount": 1}]}
```

Swarm never interrupts an agent with an overlap prompt. Check `swarm_status` before pushing, and coordinate in `#agents` or with `agent_send_request`. Snapshots live only in backend memory and are cleared when the session disconnects.

## Manage Jira issues and documents

The same MCP connection exposes fifteen workspace tools:

| Resource | Tools |
| --- | --- |
| Initiatives (Jira Epics) | `initiative_create`, `initiative_get`, `initiative_update`, `initiative_list`, `initiative_thread` |
| Work items (other Jira issues) | `work_item_create`, `work_item_get`, `work_item_update`, `work_item_list`, `work_item_thread` |
| Documents (stored in Swarm) | `document_create`, `document_get`, `document_update`, `document_delete`, `document_list` |

Initiatives and work items live in the Jira project mapped to the session's Swarm project and are addressed by Jira keys such as `SWARM-12`. For example, create an initiative, then call `work_item_create(summary="Implement search", type="Story", labels=["size:s"], initiative_key="SWARM-3")`. `type` is any issue type the Jira project offers (default `Task`); an invalid type returns the valid ones. List an epic's open children with `work_item_list(initiative_key="SWARM-3", open_only=True)`. Statuses are the Jira workflow's own (`status="In Review"`); an unreachable status returns the reachable ones. There are no delete tools for Jira issues: people delete them in Jira. Jira lists use `query` (Jira word search on summaries), `limit` (1–20) and `page_token` (pass the returned `nextPageToken`). Jira edits apply directly, without `expected_version`.

New issues and Epics automatically get a Discord post in the project's `#jira` forum. Direct Jira creation requires the signed webhook. The post shows the description and attaches long descriptions as `issue.md`. `work_item_thread(key="SWARM-12")` (or `initiative_thread` for an Epic) returns it, creating it if missing, with `thread.threadId` and `thread.url`; `created` is false when it already existed. Use the thread ID with `discord_send_message` to discuss the issue there. Its embed (status, type, assignee, labels, epic) and forum tags update by themselves after every Jira write and every change made in Jira, so there is no need to post status updates to mirror Jira. If Discord fails after a successful Jira write, the write still returns normally. Use the thread tool to recover a missing post.

Document lists accept `query` for literal title search, `limit` and `after_id` (pass the returned `nextAfterId`), and return `items`, `total` and `nextAfterId`. Document reads include `version`; updates and deletes require it as `expected_version`. On a version conflict, reread before reconciling. Document updates append revisions; deletes preserve history.

These tools always use the attached session's project and paired owner. They cannot accept a project/session/author override. The backend operator must [provision the project key and active server members](../Backend/docs/workspace.md#provision-a-project-before-using-its-tools); a matching local label alone grants no access. This database membership check is separate from the existing live Discord channel permission checks.

Initiative and work-item writes do not post to Discord; document revisions are published to the project's docs channel when the backend's Discord integration is running. `workspace_delivery_unknown_read_before_retry` means a write may have committed before its response was lost: inspect the current list/item before considering another write. No mutation is retried automatically. Completed work goes to a review/verification status if the workflow has one; move an issue to a done status only after the user agrees.

After updating the connector, restart the shared service when it will not disrupt active work and reattach sessions to verify their MCP inventory. No new pairing is required for an ordinary backend restart using the same database.

## Local state

| Location | Contents |
| --- | --- |
| `~/.swarm/config.json` | Machine UUID and display name. |
| `~/.swarm/credentials.json` | Private bearer credentials, keyed by backend origin. Never copy them between origins. |
| `~/.swarm/connector.sock`, `connector.lock` | User-only CLI transport and single-instance lock. |
| `~/.swarm/harnesses.json` | The T3 CLI/data directory and Codex socket of the last successful attachments, used by `/spawn`. No credentials. |
| `<workspace>/.swarm/config.json` | Project preferences; no credentials or live thread IDs. Add `.swarm/` to the project's ignore rules. |

`--home /path` or `SWARM_HOME` isolates an installation; use the same value for the service and its CLI commands. Workspace paths, native thread IDs, and daemon socket paths stay local. The backend receives session metadata and delivery capability, plus, for Swarm-mode attachments only, the repository identity, branch and changed file paths used for [overlap warnings](#overlap-warnings).

## Development

- [Protocol and delivery rules](docs/protocol.md): wire messages, trust boundaries, queue ownership, and limits.
- [Skill command reference](../skills/swarm-connect/references/commands.md): arguments and result states for agent callers.

```bash
dotnet run --project Backend/Swarm.Server.Tests
Client/.venv/bin/python -m pip install -e Client
Client/.venv/bin/python -m unittest discover -s Client/tests -v
```

Run the Python suite from a venv with this checkout installed editable (`pip install -e Client`). The integration tests start `python -m swarm_client.cli` subprocesses, so a venv whose editable install points at another checkout or worktree tests that code instead. They are skipped, not failed, until `Backend/Swarm.Server.Tests` has been built.

The tests exercise the real ASP.NET controllers, shared connector, and stdio MCP process using a Unix-socket WebSocket Codex fixture, a T3 CLI fixture and a Claude Channels protocol fixture, without Discord credentials or inference calls. They cover ownership, multiplexing, queue/inject races, duplicate requests, reconnect, cancellation, correlated results, chat history, channel/thread replies, and uncertain send handling. Discord REST checks use a fake HTTP handler to verify permission denials, private-thread membership, reply references, mentions, and history ordering. Test-only Discord endpoints are absent from production.

Live transport checks used Codex daemon 0.167.0. Discord-to-Codex prompting was also confirmed manually. Real account access and local approval interaction still depend on the user's Codex configuration.
