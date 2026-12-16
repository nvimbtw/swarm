# Connector command reference

Commands return JSON; inspect it even when the exit code is nonzero. `serve` runs until stopped. Invoke `swarm --home /path …` or set `SWARM_HOME` consistently to isolate an installation; the default is `~/.swarm`.

If `swarm` is unavailable, resolve this skill's source path to the Swarm checkout. From that checkout, create `Client/.venv` with `python3 -m venv Client/.venv`, install with `Client/.venv/bin/python -m pip install -e Client`, and use `Client/.venv/bin/swarm`. Do not assume the user's current workspace is the Swarm repository.

| Command | Arguments and result |
| --- | --- |
| `serve` | Starts the shared local service. It must outlive the CLI call; use a persistent process mechanism or separate shell. |
| `status` | Returns running version, machine identity, backend links, and local attachments. No backend argument. |
| `pair-start` | `--backend <origin>`. Returns the exact `/swarm-pair` command to run in Discord. |
| `pair-complete` | `--backend <origin> --code-stdin`. Feed the eight-digit Discord code through stdin, never a command-line argument. |
| `connect` | `--workspace <absolute-path> --backend <origin> --project <label>`, with optional `--harness codex\|claude\|t3`, `--name`, `--mode solo\|swarm`, `--harness-session-id`, and `--codex-socket`. |
| `sessions` | `--backend <origin>`. Queries backend registrations owned by the paired Discord account. |
| `mcp` | Starts a stdio MCP server using `--backend`, `--workspace`, and either `--session <swarm-session-id>` or `--harness-session-id <native-id>` (defaults to `CODEX_THREAD_ID`). Requires the existing service and a registered attachment. Native Codex installs `mcp --auto`. Claude and T3 use `--auto-harness claude|t3` with verified harness identity and their own setup; T3's entry is named `swarm-t3`. Every automatic mode uses `T3CODE_THREAD_ID` when it is set, and T3 subagent threads act as their connected parent (no disconnect). |
| `disconnect` | `--backend <origin> --session <swarm-session-id>`. Removes only that attachment. |

`connect` saves backend, project, and mode preferences in the workspace's `.swarm/config.json`. Later commands can reuse those settings; use `--workspace` when operating elsewhere. A project is currently a label, not an authorization boundary.

Codex, Claude Code and T3 Code default to control. Use the current harness identity from `T3CODE_THREAD_ID`, `CLAUDE_CODE_SESSION_ID` or `CODEX_THREAD_ID`, in that order. The Swarm session ID is derived from that conversation ID (plus machine, Discord owner and backend), so reconnecting the same conversation, even after a connector restart, keeps its Swarm ID. No directory or title can identify a conversation.

Discord `/spawn` starts a new T3 or Codex conversation on the owner's machine through this service and registers it like `connect`. It reuses the T3 CLI and Codex socket of the last successful attachment (remembered in `harnesses.json` under the connector home), so connect one T3 thread first if `swarm serve` lacks `T3CODE_CLI_PATH`. See [/spawn](../../../Client/README.md#start-a-new-conversation-with-spawn).

`--registration-only` explicitly requests metadata without Discord delivery. A custom Codex daemon uses `--codex-socket /absolute/control.sock`. A T3 installation can specify its CLI and data directory through `T3CODE_CLI_PATH` and `T3CODE_HOME`. See [harness setup](../../../Client/README.md#connect-an-existing-conversation).

| State | Interpretation |
| --- | --- |
| `registered` + `delivery.ready: true` | Backend acknowledgment and verified Discord control; full chat readiness also requires `mcp.ready: true`. |
| `registered` + `delivery.state: registration_only` | Metadata only; hidden from `/agent`. |
| `registered` + `delivery.state: verify_channel` | Claude Code is registered and waiting for the Channels probe before it appears in `/agent`. |
| `pending` | Waiting for backend registration. Do not report it as connected. |
| `pairing_required` | Discord verification is needed. Pairing expires after five minutes with five incorrect attempts allowed. |
| `rejected` | Backend refused registration. |
| `authenticated` | Credential issuance succeeded; no session registration is implied. |

MCP calls use the existing shared backend WebSocket and check the paired owner’s Discord permissions; they do not start another harness. Channel and thread IDs come from incoming `/agent` prompt context or an explicit destination. Keep detailed work local and use MCP for concise shared updates. Native controlled `connect` installs and refreshes MCP through the existing daemon, then verifies `mcp.ready`. No separate MCP pairing, manual config edit, or harness restart is required on a supported daemon. Claude Code returns an exact resume command. T3 returns a stdio configuration. Both use a live `swarm_status` check. See [MCP setup](../../../Client/README.md#give-the-harness-discord-mcp-tools).

Solo permits only the paired owner. Swarm also permits active members of the session's provisioned project; an unprovisioned project means owner only. `/agent` queues by default; native Codex Inject requires an active turn and rejects model/reasoning changes. Explicit settings persist in Codex, results return to the originating Discord channel, and approvals stay local.

Service restarts lose attachments/waiting requests but retain credentials; backend restarts retain SQLite credentials but discard live request correlation. Updating files does not reload the service: check its running version, restart only when active work will not be disturbed, then reattach. Disconnect explicitly when finished; conversation-close detection is not implemented. After uncertain delivery, check the local conversation before resending.

See [connector setup and troubleshooting](../../../Client/README.md) and [protocol details](../../../Client/docs/protocol.md).
