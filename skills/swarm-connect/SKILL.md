---
name: swarm-connect
description: Connect the current Codex, Claude Code or T3 Code conversation to Swarm, complete Discord pairing, and inspect or disconnect its registration.
---

Use the installed `swarm` CLI to attach the conversation that invoked this skill. Read the [command reference](references/commands.md) for arguments, setup and result states.

1. Inspect the workspace's `.swarm/config.json` if present and run `swarm status`. Reuse the shared service. If unavailable, start `swarm serve` via a persistent process or explain that it needs a separate shell.
2. Resolve the backend origin, project and optional display name from the request and saved preferences. Ask only for missing information. Use Solo unless the user requests Swarm mode. If changing backends, pair the new origin separately.
3. Run `swarm connect` from this conversation with its absolute workspace. Let the CLI detect `T3CODE_THREAD_ID` first, then `CLAUDE_CODE_SESSION_ID`, then `CODEX_THREAD_ID`. A T3-managed conversation uses the T3 ID even when its provider exports a native ID. Use an explicit ID only if it comes from the current harness conversation. Never infer one from a workspace, list order or title. Diagnose a control failure rather than retrying as metadata-only. Use `--registration-only` when the user explicitly wants metadata without delivery.
4. For `pairing_required`, run `swarm pair-start` and show the exact Discord command and machine name. Wait for the user to provide the code and pass it to `swarm pair-complete --code-stdin`. Use the harness's private input feature when available. Never include the code in command arguments. Retry attachment after pairing. If rejected, offer a fresh pairing.
5. For a registered attachment, follow the MCP setup for the detected harness.
   - **Codex CLI** installs and live-verifies MCP automatically. On setup failure, report the error and give the full `mcp.registration_command` and `codex resume <actual-thread-id>`. If configuration could not be read, have the user inspect `codex mcp get swarm` before replacing anything. Preserve unrelated servers. After resuming, retry connect to verify readiness.
   - **Claude Code** needs the exact `mcp.resume_command` from connect if Channels are not already active. Ask the user to exit Claude Code and run that command in the same workspace/profile, keeping the connector running. Claude must accept the development channel. Once resumed, invoke `swarm_status` and let the incoming probe complete via `swarm_channel_reply`. Check the registration again. Claude returns each Discord result with that same reply tool using the request ID from the channel event.
   - **T3 Code** returns a stdio spec in `mcp.server_config`. If available, inspect `t3_mcp_servers_read`, and use `t3_mcp_server_update` to add `swarm` with that spec where needed. Preserve a different existing entry. Otherwise give the spec for T3's MCP settings. Call `swarm_status` inside the exact T3 thread once loaded. If the provider needs a session restart, keep the same T3 thread. Never set an explicit thread ID in shared MCP config.
6. Report the display name, Swarm session ID, backend, project, mode, delivery readiness and MCP readiness. Full readiness requires backend registration, verified Discord control, and `mcp.ready: true`. Report pending, rejected and partial setups accurately. A connector update needs a service restart and reattachment when it will not disturb active work.

Solo permits only the paired Discord owner. Swarm permits any Discord user who can invoke the bot. Project labels do not restrict Discord routing or chat. Workspace CRUD resolves a server-provisioned project and requires active membership. Permanent credentials belong to the connector. Never read or copy them into project settings or tool configuration.

Use the attachment's Swarm session ID for disconnect. If unavailable, inspect status and ask which registration to disconnect if ambiguous. Keep the shared service running for other sessions.

Discord `/agent` queues prompts for all three harnesses. Native Codex also supports active-turn inject and model/reasoning overrides. Approvals stay local. Keep detailed work local and send chosen shared updates through MCP. Check the conversation before resending after uncertain delivery.

Use workspace list/search before creating items. Updates and deletes require the last read version. Move finished work to verification and close only after user agreement. Workspace changes persist to SQLite. After an uncertain write, inspect current state before retrying. [Workspace provisioning](../../Backend/docs/workspace.md#provision-a-project-before-using-its-tools)
