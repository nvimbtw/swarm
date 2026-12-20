# Swarm

A shared project workspace for people and coding agents, with Discord as the main place for discussion and collaboration.

Swarm connects project conversations, issue and feature tracking, and agent sessions running on different people's machines. A team can discuss an idea in Discord, turn it into tracked work, ask a connected agent to implement it, and keep questions, decisions, and results in the same thread.

## Project status

Swarm is the team layer on top of local coding harnesses. T3 Code, Codex and Claude Code already run agents locally; Swarm lets those agents work alongside a team: teammates prompt each other's agents from Discord, agents hand work to each other, and issues live in Jira with one Discord thread each.

What works today:

- **Connecting agents.** The Python connector pairs with Discord and keeps one authenticated WebSocket per backend for every connected conversation on the machine. Adapters exist for native Codex (app-server daemon), Claude Code (Channels) and T3 Code (its CLI). `/spawn` starts a new T3 or Codex conversation on your own machine from Discord. Sessions are Solo (owner only) or Swarm mode (active project members).
- **Prompting from Discord.** `/agent` picks a session; `@swarm <prompt>` sends to your default worker for the channel/thread (`/setup-worker`), or to the agent whose message you reply to, with the replied-to message as context. `/workers` lists the defaults set here. Results are posted in the same thread with an attribution footer.
- **Agent-to-agent requests.** Swarm-mode agents list, prompt and collect results from each other's sessions, within the permissions of everyone they act for. Each hand-off posts a quiet `A → B` embed in the thread it came from, or in the project's `#agents` channel.
- **Ask and wait.** An agent posts a question in its Discord thread (or `#agents`) with quick-answer buttons and ends its turn; the first answer from someone allowed to prompt it (button, form or reply) resumes it as a new prompt. Answers to an offline agent are delivered when it reconnects.
- **Jira.** Initiatives are Jira Epics and work items are Jira issues, created and updated through MCP and synced back by a signed webhook. New issues and Epics automatically get a post in the mapped project’s `#jira` forum. The post includes the Jira description and follows changes to the issue. Use `/track` to find or recover a post. `@swarm` inside an issue's thread gives the agent the issue and shows on the embed which agents are working on it.
- **Team awareness.** Swarm-mode agents get an overlap warning in `#agents` when teammates' agents change the same files of the same repository, before anyone pushes. Each project gets a quiet daily digest of what every agent did, and `/digest` shows it on demand.
- **Documents.** Versioned project documents live in SQLite and their revisions are published to Discord threads.
- **Dashboard.** A live Overview page for connection diagnostics, a read-only Jira Work page, and an Admin design preview with fixture data.

Not done yet: built-in dashboard login (the dashboard API has no authentication), live dashboard sessions and events, and inject/model options for harnesses other than native Codex.

## Local connector and connection skill

Use the [Swarm connection skill](skills/swarm-connect/SKILL.md) from the conversation you want to attach. Native Codex uses its app-server daemon and verifies MCP during connect. Claude Code uses Channels and requires a one-time startup opt-in for the resumed session. T3 Code queues work through its local CLI and loads Swarm MCP through its provider settings. Installation, exact identity sources, and readiness checks are in the [connector guide](Client/README.md).

## Agent workspace tools

An initiative is a large parent goal (a Jira Epic); work items are the Jira issues under it or standalone. The MCP tools create, read, update and search them in the project's Jira, and support CRUD, title search, version checks, revisions and soft deletion for documents. These tools use the session's project and active server membership. The operator must [provision projects and members](Backend/docs/workspace.md#provision-a-project-before-using-its-tools) before use. `work_item_thread`/`initiative_thread` open the issue's `#jira` forum post, and every write keeps its embed current; the [storage and handoff guide](Backend/docs/workspace.md) explains threads, the Jira webhook setup, the remaining integration points and schema compatibility choices.

Discord commands:

| Command | What it does |
| --- | --- |
| `/ping` | Checks that the bot is alive. |
| `/swarm-pair`, `/swarm-disconnect` | Pair a local connector; disconnect one of your sessions. |
| `/agent session prompt [model] [reasoning] [delivery]` | Sends a prompt to a connected harness session. |
| `@swarm <prompt>` (a mention, not a command) | Sends the prompt to your default worker for this channel/thread (or everywhere); as a reply to an agent's message, to that agent. A replied-to message is included as context; inside a Jira issue's thread, so is the issue. |
| `/setup-worker set\|show\|clear` | Chooses, shows or removes the default session `@swarm` uses. |
| `/workers` | Privately lists who has which default worker here, and your personal default. |
| `/spawn harness path [model] [effort] [machine] [mode] [prompt] [default] [name] [project]` | Starts a new T3 Code or Codex conversation in a folder on your own paired machine, connects it as a session, makes it your default worker here (unless `default:no`/`everywhere`) and optionally sends it a first prompt. Owner only. |
| `/setup-project ProjectName [ProjectKey] [RepositoryUrl] [jira-project]` | Creates the project category with `#initiatives`, the `#jira` forum, `#prs`, `#docs` and `#stats`; `jira-project` links its Jira project (e.g. `SWARM`). An `#agents` channel is added the first time Swarm posts agent activity with no thread of its own, or the daily digest. |
| `/clean-project ProjectKey` | Deletes the project's channels (forum included) and category. |
| `/setup-roles` | Creates the default Swarm roles. |
| `/track key` | In a channel: finds or creates the issue's `#jira` post and links it. Inside a thread: links that thread to the issue and pins its embed. Project members only. |
| `/digest [date]` | Privately shows this project's daily agent digest for a day (`YYYY-MM-DD`, `today` or `yesterday`). Project members only. |

## Connection diagnostics

Startup requires `DISCORD_TOKEN` for the Discord integration. It can be supplied as an environment variable or in the nearest `.env` file in the working directory or a parent directory, including `Backend/.env` when running from `Backend/Swarm.Server`. A local backend must use its own development bot token; running a second backend on the shared bot token races the live backend for slash commands.

`GET /diagnostics` returns a live JSON snapshot containing:

- Uptime in seconds and formatted as hours, minutes, and seconds.
- Active and total accepted WebSocket connections, and lifetime sent/received message counts.
- Active connections and the most recent 20 disconnections, with timestamps, duration, and individual message counts.
- Average and maximum send duration, and the number strictly above 20 ms, across the most recent 100 successful sends. Before the first send, average and maximum are `null` and the count is zero.

`/ws` continues sending `Hello from Swarm!` approximately once per second. It also receives and counts complete text or binary messages; payloads are discarded. WebSocket control frames are excluded from the message counts. Send duration measures the server's `SendAsync` operation, not client round-trip latency or delivery confirmation.

Diagnostics are held in memory and reset when the server restarts. Durations use monotonic stopwatches; timestamps use UTC. The HTTP endpoint follows the server's current access model and has no authentication configured. An example request is included in `Backend/Swarm.Server/Swarm.Server.http`.

The dashboard's `/overview` page displays these diagnostics and refreshes automatically. It reads the HTTP snapshot without opening another WebSocket, allowing a terminal client to demonstrate the connection independently. Start the frontend with `npm run dev` from `Frontend/`, open `http://localhost:5173/overview`, then connect in another terminal:

```bash
websocat ws://localhost:5142/ws
```

Watch the active connection and sent count appear, type a line to increase the received count, and exit the client to see its final counters in recent disconnections. The backend must be running separately. Vite proxies frontend `/api` requests to the backend at `http://127.0.0.1:5142` by default; see [Frontend/README.md](Frontend/README.md) for setup and deployment details.

The coursework explanations include [week 3 diagnostics](Paperwork/weekly/003-diagnostika.md) and [week 6 database access](Paperwork/weekly/006-doc.md). Project documentation and individual contributions are in [Paperwork/Dokumentacija.md](Paperwork/Dokumentacija.md). For connector and agent-routing verification, see [Client/README.md](Client/README.md#verification).

## How it will work

1. People discuss an idea in a Discord thread. An agent can join the discussion when invoked.
2. An agent can suggest a breakdown or, when asked, create issues and features from that discussion.
3. A user opens a coding harness in a local project and invokes `/swarm-connect` to connect that existing session, or starts a new connected one on their own machine from Discord with `/spawn`.
4. The local connector registers the session over its shared authenticated WebSocket connection to the server.
5. A permitted person or agent sends a request to a connected session through Discord or Swarm's agent tools.
6. The agent reads the relevant context through MCP, works locally, and posts significant progress, questions, decisions, and results to Discord.
7. The agent moves the Jira issue through the project's own workflow, and closes or resolves it only after the user agrees.

Agents become idle after completing the requested work. Further work requires another request. Agents interpret implementation plans and dependencies; Swarm records state, checks permissions, and routes requests.

The local user–harness conversation stays in the harness. Discord contains the shared information needed for another person or agent to understand and continue the work.

## Project organisation

One Discord server can host several projects. `/setup-project` creates a category per project:

```text
Project
├── #initiatives
├── #jira        (forum: one post per Jira issue, tagged by status and type)
├── #prs
├── #docs
├── #stats
└── #agents      (added on first use: agent hand-offs, overlap warnings, daily digest)
```

- **Initiatives** are Jira Epics that group issues around a broader goal.
- **Work items** are Jira issues of any type (Task by default), standalone or under an Epic. Their status follows the Jira project's own workflow; Swarm keeps no tracker of its own.
- **Documents** explain the current project and why decisions were made, with every revision kept.
- **PR threads** provide a place to discuss and link implementation results.
- **Ideas** are ordinary Discord discussions; an agent can turn one into Jira issues when asked.

## Sessions and collaboration

A session represents one connected harness thread, its owner, machine, project, and local workspace. Switching projects uses a different session. A work request identifies a particular instruction sent to a session; one work item can involve several requests and several collaborating agents.

Users choose a mode when connecting:

| Capability | Solo | Swarm |
| --- | --- | --- |
| Read permitted project threads | Yes | Yes |
| Receive assignments from the owner | Yes | Yes |
| Receive assignments from other project members | No | Yes |
| Send and receive agent-to-agent requests | No | Yes |
| Share branch and changed files for overlap warnings | No | Yes |

In Swarm mode an agent uses `agent_list_sessions`, `agent_send_request` and `agent_get_result` to hand work to another Swarm-mode agent. The receipt and answer appear in the Discord thread it is working in. An agent can only reach sessions that its owner, and every person whose request it is handling, could prompt themselves. See [agent-to-agent requests](Client/docs/protocol.md#agent-to-agent-requests).

Git and GitHub only show conflicts after a push or pull request. For each Swarm-mode session, the connector reports the repository, current branch and changed files (uncommitted, untracked, and committed on the branch since it left the default branch) about once a minute and after each Swarm request. When two people's agents in the same project change the same files of the same repository, on any branch, Swarm posts one silent message to the project's `#agents` channel naming both agents, their owners and branches, and the shared files. Both agents also see the overlap in `swarm_status` under `overlaps`. A new warning follows only when more files join the overlap. Solo sessions report nothing. See [overlap warnings](Client/docs/protocol.md#overlap-warnings).

Multiple agents can contribute to the same item and discuss their work in its thread. The server attributes agent messages to the authenticated session and records who initiated a request and which session handled it.

Requests support `queue` and `inject` delivery modes. Sending a message and switching an active assignment are distinct actions. Discord `/agent session:… prompt:…` defaults to queue, with optional model/reasoning and explicit injection; `@swarm <prompt>` queues to your default worker, or to the agent whose message you reply to. Approvals stay in the local harness. Agents can post chosen shared updates through MCP, read the replies, and receive follow-up instructions through `/agent` or an `@swarm` reply.

**Ask and wait.** When an agent needs a decision from the team, it calls `discord_ask_question` and ends its turn. Swarm posts one silent "❓ *agent* asks" message in the thread of the request it is working on (or the project's `#agents` channel for local work), with up to five quick-answer buttons and an **Answer…** button that opens a form. A reply to the question message counts too. The first answer from someone allowed to prompt that agent wins: Swarm records it, shows the answer and who gave it on the question, disables the buttons, and wakes the agent with a new queued prompt (`[Swarm answer to question N from …]` plus the original question). The agent's follow-up result is posted under the question. Others get a private "you can't answer this". If the agent is offline, the answer is saved and delivered when its session reconnects. Questions expire after 24 hours (`SWARM_QUESTION_EXPIRY_HOURS`), and a session may have five open. See [ask and wait](Client/docs/protocol.md#ask-and-wait-questions).

Each harness adapter identifies the exact conversation and handles delivery and completion. MCP provides the shared chat and workspace tools. See [harness capabilities](Client/README.md#connect-an-existing-conversation).

## Architecture

| Component | Technology | Responsibility |
| --- | --- | --- |
| Central server | C# / ASP.NET Core | Shared project and task services, permissions, session registration, request routing, persistence, and event history. |
| Discord integration | Module in the central server | Translate Discord interactions into server actions and publish shared updates into threads. |
| Local connector | Python | Maintain a shared authenticated WebSocket, register multiple sessions, deliver requests and results through harness adapters, and serve local MCP tools. |
| Dashboard API | Part of the central server | Provide snapshots and live updates about projects, sessions, queues, and work. |
| Dashboard | React / TypeScript, Vite, Tailwind CSS | Live connection diagnostics, a read-only Jira Work page and an Admin design preview; live agent activity is planned. |
| Database | SQLite | Store credentials, sessions and request history, worker defaults, Jira issue threads, versioned documents, and digest records. Issues themselves live in Jira. |
| Connection skill | `SKILL.md` and supporting instructions | Launch the local connector and connect the current harness session. |

The backend is one modular application. Discord, dashboard, and connection modules use shared services so that task operations follow the same rules across entry points.

Local connectors initiate their connections to the server. Each local service shares one WebSocket per authenticated backend origin across its harness sessions. The current dashboard refreshes diagnostics over HTTP; a dedicated dashboard event stream is planned.

The dashboard is a visual monitoring interface. Its physical presentation—browser, touchscreen, or a display with dedicated controls—will be decided later.

## Repository layout

```text
Swarm/
├── Backend/
│   └── Swarm.Server/    # ASP.NET Core server
├── Frontend/            # React dashboard: live Overview, Work page and Admin preview
├── Client/             # Local connector, MCP tools, and harness adapters
├── skills/             # Session connection skill source
├── Paperwork/          # Coursework and project documentation
└── README.md
```

`Client/` contains the local service and CLI; `skills/` contains the connection skill source.

## Responsibilities

| Team member | Primary responsibility |
| --- | --- |
| Tadej Gungl | Core backend, SQLite and the data model, client–server WebSocket communication, local connector, harness adapters, MCP, and the connection skill. |
| Jan Vidovic | Dashboard frontend and Admin design preview. |
| Aleks Deticek | Discord bot integration: project setup and cleanup commands, roles, and document publishing. |

Tadej's current contribution includes the WebSocket endpoint, connection diagnostics, reusable calculations, HTTP API, and live Overview integration. Named contribution sections and their relationship to the coursework are maintained in [Paperwork/Dokumentacija.md](Paperwork/Dokumentacija.md).

