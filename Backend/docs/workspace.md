# Workspace storage, Jira and Discord handoff

Initiatives and work items live in **Jira Cloud**. Each Swarm project maps to one Jira project on the single configured site: an initiative is an Epic in that project, a work item is any other issue (Bug, Story, Task…), and linking a work item to an initiative sets the Epic as its parent. Agents keep using the Swarm `initiative_*` and `work_item_*` MCP tools; the backend forwards them to Jira. Versioned **documents** stay in Swarm's SQLite database and are published to Discord as before.

Every Jira issue, Epics included, has **at most one Discord thread**: normally a post in the project's `#jira` forum, or an existing thread linked with `/track`. The thread's embed is edited in place whenever the issue changes through Swarm or directly in Jira (see [Jira issue threads](#jira-issue-threads)).

The old tracker tables (Initiative, WorkItem, WorkItemLink, WorkItemEvent and the WorkItemOverview view) are dropped at startup by `DatabaseMigration.DropLegacyTrackerAsync`, and fresh databases never create them. Thread rows they pointed at are kept, so Questions that reference those threads stay valid.

## Jira setup

Set three values in the environment or the nearest `.env` (loaded the same way as `DISCORD_TOKEN`):

```dotenv
JIRA_BASE_URL=https://your-site.atlassian.net
JIRA_EMAIL=bot-account@example.com
JIRA_API_TOKEN=...   # https://id.atlassian.com/manage-profile/security/api-tokens
```

`Jira:BaseUrl`, `Jira:Email` and `Jira:ApiToken` in appsettings take precedence when set. The backend uses the Jira Cloud REST API v3 with basic authentication (email + API token), so issues are created and edited as that Atlassian account; it needs Browse, Create, Edit and Transition permissions in the mapped projects. If any value is missing the backend still starts, documents and Discord work normally, and the initiative/work-item tools return `jira_not_configured`.

Then map each Swarm project to its Jira project key, either with `/setup-project jira-project:SWARM` in Discord or with `JiraProjectKey` in the project configuration (see below). The key is stored in `Project.JiraProjectKey`; projects without one return `jira_project_not_configured`. Like `RepositoryUrl`, omitting the setting later keeps the stored key.

### Optional: deleting old Done issues

The backend can permanently delete Jira issues that have been in the Done status category, with no update, for a set number of days. It is **off by default**, because Jira Cloud has no recycle bin for deleted issues. To turn it on, set a retention period in days (1–36500):

```dotenv
JIRA_DONE_RETENTION_DAYS=30   # or Jira:DoneRetentionDays in appsettings, which wins
```

The cleanup runs once at startup and then every 24 hours, only in Jira projects mapped to a Swarm project. Any edit, comment or transition resets an issue's age. Subtasks are never deleted along with their parent; an issue Jira refuses to delete (for example one that still has subtasks, or when the Jira account lacks the **Delete issues** permission) is logged and tried again on the next run. An unusable value leaves the cleanup off and logs a warning at startup.

## Dashboard work API

The dashboard reads issue summaries through the backend, which uses the server-side Jira credentials above:

- `GET /api/dashboard/projects` lists Swarm projects that have a Jira project mapping.
- `GET /api/dashboard/work/{swarm-project-key}?limit=50&pageToken=...` returns a page of Jira issues and the next Jira page token. `limit` is 1–100.

These routes are read-only and do not return Jira credentials or issue descriptions. The dashboard has no login today, so anyone who can reach the backend can read issue summaries from its mapped Jira projects. The Vite development proxy forwards `/api/dashboard` without stripping the `/api` prefix.

### Jira webhook (after the backend is reachable from the internet)

Changes made directly in Jira reach Discord through a webhook. Nothing in Swarm registers it; a Jira administrator does, once the backend runs behind its tunnel:

1. Generate a long random secret (for example `openssl rand -hex 32`) and set it on the backend as `JIRA_WEBHOOK_SECRET=...` in `.env` (or `Jira:WebhookSecret`). Restart the backend.
2. In Jira: **Settings → System → WebHooks → Create a WebHook** (or `POST /rest/webhooks/1.0/webhook`).
   - **URL:** `https://<your-tunnel-host>/api/jira/webhook`
   - **Secret:** the same value as `JIRA_WEBHOOK_SECRET`. Jira then signs each delivery with `X-Hub-Signature: sha256=<HMAC-SHA256 of the body>`. Jira never shows the secret again; to rotate it, set a new one in both places.
   - **Events:** Issue → *created*, *updated* and *deleted*. Nothing else is needed.
   - **JQL filter (optional):** `project in (SWARM)` to limit deliveries to the mapped projects.
   - Leave **Exclude body** unchecked: deletions are rendered from the delivered issue.
3. Save. Changing an issue's summary in Jira should update its Discord embed within a few seconds.

The endpoint accepts only a valid `X-Hub-Signature`. A missing or wrong signature gets **401**, and without `JIRA_WEBHOOK_SECRET` every request gets **503**. A secret in the URL is deliberately not supported, because URLs end up in proxy and tunnel logs. Verified deliveries are answered with 200 at once and applied by a background queue. On creation, Swarm reads the issue from Jira and publishes it to each project mapped to its current Jira project key. The saved Jira ID and key prevent duplicate posts when both MCP and a webhook report the same creation. Update and deletion events affect existing links only. Include all intended projects in the webhook filter.

## Diagram coverage

Before this change, eight of the nineteen tables in `Paperwork/Database.drawio.xml` existed: User, Member, Server, Machine, Harness, Session, WorkRequest, RequestEvent. MachineCredential is an additional authentication table.

`WorkspaceSchema` adds Project, Channel, Thread, Document, DocumentRevision, DocumentMessage, Question and IssueThread. Startup applies the additions transactionally and can run repeatedly against an existing database. It also adds the nullable `Project.JiraProjectKey` column to existing databases. The [daily digest](#daily-agent-digest) adds IssueTouch, ProjectDigest and the nullable `WorkRequest.DiscordChannelID` column. The diagram's former Initiative, WorkItem, WorkItemLink and WorkItemEvent tables moved to Jira and are dropped.

`IssueThread` links a Jira issue to its one thread: `(ProjectID, JiraIssueKey)` is the primary key, `ThreadID` is unique and references Thread, and the row stores the Jira issue id (so webhooks follow an issue whose key changed), the `EmbedMessageID` edited in place and `DeletedInJiraAt`. It is a separate table rather than columns on Thread because "one thread per issue per project" needs the project in the same row, and Thread only reaches a project through Channel. Thread stays a generic Discord thread record shared with Documents and Questions.

Compatibility choices:

- Existing sessions keep their free-text `ProjectId` and user ownership. `WorkspaceProjectID` and `OwnerMemberID` add relational bindings without breaking the connector protocol. SQLite treats `ProjectId` and `ProjectID` as the same column name, so the extra name is necessary.
- WorkRequest keeps RequesterUserID and Status, adding RequesterMemberID and CreatedAt. Harness keeps Name rather than the diagram's Type. Session keeps SessionName rather than Name. Existing RequestEvent output/error fields remain.
- Discord category, channel, thread and message references are nullable where creation must work before Discord publishing. No fake Discord identifiers or threads are generated.
- Version and UpdatedAt columns support safe edits; Project.Key binds the connector's project label to a provisioned project.
- Question was a placeholder (RequestID and ThreadID NOT NULL, no session, channel, answer or expiry) that nothing wrote. Ask-and-wait needs questions from local work (no request) and from channels that are not registered threads, so `DatabaseMigration.RebuildQuestionAsync` rebuilds it once, inside the startup transaction, carrying any old rows over (session from their request, channel from their thread). It now has SessionID (asking session), nullable RequestID (the request being handled) and ThreadID (set when the channel is a thread Swarm already tracks; no Channel/Thread rows are created for questions), DiscordChannelID, Options (JSON), Answer, AnsweredByUserID (every answerer has a User row; AnsweredByMemberID is null for a session owner without project membership), AnswerRequestID (the `agent.answer` request that delivered it) and ExpiresAt. State is `open`, `answered`, `delivered`, `delivery_unknown` or `expired`. See [ask and wait](../../Client/docs/protocol.md#ask-and-wait-questions).
- WorkRequest.ThreadID references the Discord thread (Thread.ID) a prompt was sent from. It is written only for prompts sent from a Jira issue's thread ([agents on an issue](#agents-on-an-issue)), and indexed by `IX_WorkRequest_Thread`. The column predates that use and has no foreign-key declaration, so existing databases need no migration; WorkItemID stays unused.

## Discord integration points

Document writes commit before Discord side effects. Documents have a nullable unique ThreadID reference. When the project's `docs` channel is mapped, the Discord publisher creates a thread, attaches it to the document and sends a create/update summary. Deletes archive the linked thread and mark the database mapping deleted. Jira issues are mirrored by one embed per issue thread, described below. DocumentRevision.PublishState starts as `pending`; publishers atomically claim revisions before sending versioned Markdown parts, record each DiscordMessage in DocumentMessage and then mark the revision published. Discord failures are logged without failing the committed document write, and the revision remains pending. Pending revisions are retried after the next document write in the project and by a background worker (`DocumentPublishRetryWorker`) 30 seconds after startup and then every 5 minutes; already recorded parts are skipped on retry, and a claim older than 5 minutes (a crashed publisher) is taken over. Soft deletes preserve document revisions for later archival.

<<<<<<< Updated upstream
Overlap warnings also post to the project's `#agents` channel: one silent message when two teammates' Swarm-mode agents change the same files of the same repository, and another only when more files join that overlap. Activity snapshots stay in `OverlapTracker` memory; no table stores them. See [overlap warnings](../../Client/docs/protocol.md#overlap-warnings).

Use `/setup-project` to create and persist a category with `#initiatives`, the `#jira` forum, `#prs`, `#docs` and `#stats`; its optional `jira-project` option saves the Jira project key. Both `/setup-project` and `/clean-project` require Manage Channels permission or the Owner/Admin role. Re-running setup reuses its saved category and channels, and registers the caller as an active project member. Use `/clean-project` with the project key to delete the channels Swarm saved for the project (including the `#jira` forum and its posts, and `#agents`), then their category. Channels people added to the category by hand are never deleted; if any remain, the category is kept too. Saved channels that were moved out of the category are skipped. Deletions are recorded even when a later step fails, so re-running the command finishes the job. It also clears the Discord IDs from project records, detaches documents from deleted threads and removes the issue-thread links while preserving workspace history.
=======
Use `/setup-project` to create and persist a category and the standard initiative, issue, feature, PR, docs and stats channels. Both `/setup-project` and `/clean-project` require Manage Channels permission or the Owner/Admin role. Setup reuses its saved category and channels when repeated, and registers the invoking user as an active project member. Use `/clean-project` with the project key to delete the mapped channels followed by their category. It also clears the Discord IDs from project records and detaches tracked items from deleted threads while preserving their workspace history.
>>>>>>> Stashed changes

## Provision a project before using its tools

The connector's project label is not an access grant. The operator can provision a project and its server members through backend configuration (`appsettings.Development.json` or the equivalent environment configuration):

```json
{
  "Workspace": {
    "Projects": [
      {
        "Key": "swarm",
        "Name": "Swarm",
        "GuildId": "YOUR_DISCORD_SERVER_ID",
        "JiraProjectKey": "SWARM",
        "MemberDiscordIds": ["YOUR_DISCORD_USER_ID", "TEAMMATE_DISCORD_USER_ID"]
      }
    ]
  }
}
```

Use that exact `Key` with `swarm connect --project swarm`. Startup creates the Server/Project and grants the configured users active Member rows. This provisioning is additive: removing an ID from configuration does not revoke existing membership. To revoke it, set that member's LeftAt in the database and remove the configuration grant so startup does not reactivate it. All active members of the same server can use that server's projects; project-specific roles/invitations are not implemented. `/setup-project` also creates the same project/Channel records directly in Discord and adds its caller as a member; `/clean-project` deletes the project's mapped channels and category.

The same membership gates Discord prompts to Swarm-mode sessions: `/agent`, `@swarm` mentions (and every `AgentRouter` delivery) accept prompts from the session owner or from an active member of the session's project server. A Swarm session whose label isn't provisioned, or whose owner isn't an active member, is owner only. Solo sessions are always owner only. `/workers` applies the same rule to decide which people's default workers a caller may see, using the stored session while it is offline.

Every workspace call checks the attached session's paired owner against current database membership. It never trusts project, author or session overrides from a tool. Existing session registration and Discord tools continue working for labels that are not provisioned, but workspace tools return `project_unavailable_or_not_allowed` for them.

## Jira tracker tools

There are ten Jira-backed tools: create, get, update, list and thread for initiatives and work items ([threads](#jira-issue-threads)). There are no delete tools because Jira deletes are permanent; people delete issues in Jira. All of them address issues by Jira key (`SWARM-12`). A key from another Jira project, an issue moved out of the mapped project, or an unknown key returns `item_not_found`. An Epic used with a work-item tool returns `is_an_initiative`; a non-Epic used with an initiative tool returns `not_an_initiative`.

- **Create.** Initiatives use the project's Epic type (hierarchy level 1). Work items take `type`, any non-subtask, non-Epic type the project offers (`createmeta`), matched case-insensitively, default `Task`. An invalid type returns `invalid_issue_type: '<type>' is not available in SWARM; valid types: Task, Bug, Story`. `initiative_key` must be an Epic in the same project (`initiative_unavailable_in_project`). Labels and priority names pass through to Jira. New issues start in the workflow's initial status.
- **Get** returns `key`, `summary`, `descriptionMarkdown`, `type`, `status`, `statusCategory` (To Do / In Progress / Done), `labels`, `priority`, `parent` (`key`, `summary`, `type`), `assignee` (display name), `created`, `updated` and the browse `url`. Descriptions longer than 8000 characters are cut so the reply fits the socket frame (`descriptionTruncated: true`).
- **Update.** Omitted fields stay unchanged; `labels` replaces the whole set; an empty `description_markdown` clears the description; `clear_initiative` removes the parent epic. `status` is the target status name. The backend reads the issue's transitions and uses the one whose target status matches, case-insensitively. If there is no match it returns `invalid_status: SWARM-12 can move from To Do to: In Progress, In Review, Done` and changes nothing. There is no `expected_version`: Jira has no version field, so edits apply directly. Tool descriptions tell agents to reread when others may have edited the issue and to move an issue to a done status only after the user agrees. Jira does not check that conversation.
- **List** runs JQL scoped to the project (`issuetype = <Epic>` for initiatives, `issuetype != <Epic>` for work items) with optional `type`, `status`, `initiative_key` (`parent = …`) and `open_only` (`statusCategory != Done`) filters, newest first. `query` becomes `summary ~ "…"`, Jira's word search rather than a literal substring match. JQL and search operators are stripped, so query text cannot change the JQL. Paging uses Jira's `nextPageToken`: pass it back as `page_token`. Lists have no total count and omit descriptions.

Description Markdown is converted to and from Atlassian Document Format (`Jira/AdfMarkdown.cs`). Supported: paragraphs, headings, bullet and ordered lists (nested by indentation), fenced code blocks with language, block quotes, rules, hard line breaks, bold, italic, strikethrough, inline code and links. Markdown tables, images, HTML and reference links are sent as plain text. Jira-authored tables, panels, media, mentions, emoji, dates and smart links come back as readable approximations, and saving that Markdown again does not recreate those ADF nodes.

Errors: `jira_forum_unavailable`, `discord_unavailable` (thread tools only), `jira_not_configured`, `jira_project_not_configured`, `jira_project_not_found`, `jira_epic_type_unavailable`, `jira_unauthorized` (bad email/token), `jira_forbidden`, `jira_rejected_request` (Jira 400 with its field messages), `jira_rate_limited`, `jira_unavailable` (network, timeout or 5xx), `invalid_issue_type`, `invalid_status`, `initiative_unavailable_in_project`, `item_not_found` and `invalid_workspace_request`. A detail, when present, follows the code after `: `.

## Jira issue threads

New Jira issues and Epics automatically get a silent forum post. Swarm creates it after a successful MCP write, and the signed `jira:issue_created` webhook handles creation directly in Jira. Both use the same lock in `IssueThreadService` and check for an existing link before posting. Each mapped Swarm project gets at most one thread per issue. A late creation event preserves an existing thread and any newer changes.

Everyone who can see that Discord forum can read its issue descriptions, including attached text. Check the forum permissions before enabling the webhook. Mapping an existing Jira project does not import historical issues automatically.

To find an issue thread or link an older issue, use one of the following options.

1. **Agent tools** `work_item_thread(key)` and `initiative_thread(key)` return the issue's thread, creating a post in the project's `#jira` forum when it has none. The result is the item plus `thread` (`key`, `threadId`, `guildId`, `url`, `created`, `forumPost`). The usual Epic / non-Epic checks apply. These tools take no channel: every new thread is a `#jira` forum post.
2. **`/track KEY` in a normal channel** finds or creates the issue's thread and replies with its link.
3. **`/track KEY` inside an existing thread** links that thread where it is. It posts the embed there and pins it when the bot may pin; the thread keeps its name and gets no tags, because it is not in the forum. If the issue already has a thread, `/track` replies with that link instead. A thread already tracking another issue is refused.

The **embed** is the post's starter message (or the pinned message of a linked thread). It shows key and summary (linking to the issue in Jira), status, type, assignee, labels, parent epic and [the agents working on it](#agents-on-an-issue), colored by status category. If the body exceeds the available embed space, the post includes a preview and the complete Markdown in `issue.md`. It is **edited in place** after every `initiative_*`/`work_item_*` create or update made through Swarm and after every Jira webhook. It is reposted only when its message was deleted. If the thread itself was deleted, the link is dropped and the next tool call or `/track` creates a new post. When an issue is deleted in Jira, its embed turns red and says so, and the thread stays.

**Forum tags** follow the issue's Jira status and type (for example `In Progress` and `Bug`), so the forum filters like a board. Missing tags are created on demand, names are clipped to Discord's 20 characters, and at most 5 are applied. Discord allows 20 tags per forum; once it is full, new tags are skipped with a log warning and the post is still created. Updates replace the post's applied tags with the current status/type tags, and rename the post when the summary changes.

**Discord failures never fail a Jira write.** If Discord is down after a create or update succeeded in Jira, the tool still returns the item; the error is logged. A later creation webhook can recover a missing post, or use `/track` to retry. Updates refresh existing links. This keeps agents from retrying and creating duplicate issues. `work_item_thread`/`initiative_thread` write nothing to Jira, so they do report `discord_unavailable`.

**Who can use `/track`:** only active Members of the project's server, the same rule as the MCP tools. Others get a private "You're not an active member of project X". `/setup-project` registers the caller as an active member. The project is resolved from the key prefix: the project in this guild whose `JiraProjectKey` matches. When several projects share that Jira project, the one owning the channel wins; otherwise `/track` asks to be run in one of their channels. A thread in a channel no project registered yet gets a `Channel` row (type `text`) for that project.

**Projects without a `#jira` forum** (created before this change) get one in their saved Discord category on first use. Without a saved category the tools return `jira_forum_unavailable` and `/track` asks to run `/setup-project` again.

### Agents on an issue

`@swarm` and `/agent` share one delivery path, which asks an `IPromptContextProvider` for context about the channel. Inside a thread linked to a Jira issue (its `#jira` post or a `/track`ed thread):

- **Context.** The prompt starts with a short block, then `---`, then what the person wrote: `Jira issue SWARM-12: Search features (In Progress, Bug) <https://…/browse/SWARM-12>` and a hint to use `work_item_get`/`work_item_update` (`initiative_get`/`initiative_update` for an Epic). The issue is read from Jira with a 3-second timeout. When Jira fails or is not configured, the prompt still goes, with the key and the summary from the stored thread title (kept current by every embed refresh) and a note that the details may be out of date. The receipt shows only what the person typed, plus a "with Jira issue … as context" note.
- **Length.** Prompts are limited to 4000 characters. The person's text is never cut: the block shrinks first (no tool hint, then a 60-character summary, then the key alone) and is left out if even the key does not fit. In an `@swarm` reply, the quoted message gives up room before the issue block does.
- **Link.** Every request sent this way stores the thread in `WorkRequest.ThreadID`, so the issue's requests are `WorkRequest JOIN IssueThread USING (ThreadID)`.
- **Embed field.** While linked requests are queued or running, the embed has an **Agent working** field (**Agents working (n)** for several, at most five listed): `**Alice-codex** (@owner) — since 5 minutes ago`, one line per agent, with `· 2 requests` when one agent has several. When none is left it becomes **Last agent**: the agent that finished last with `completed`, `failed`, `interrupted` or `result unknown`. The field is computed from WorkRequest rows on every render, so webhook and tool refreshes keep it, and two agents finishing in any order end in the same state. Accepted requests and their final results trigger an in-place edit of the embed. That edit re-renders the issue as last shown, without a Jira call, and changes only the embed, never the post's name or tags. "Started" events do not edit the embed, so the field shows "since" (submission time), not queued vs running.
- **Restarts.** The router keeps in-flight requests in memory, so after a restart they can never report back. At startup, linked requests that are still `sending`, `queued`, `injected` or `started` are marked `unknown` ("Swarm restarted before the result arrived.") with a RequestEvent, the same way a lost connection is recorded, and their embeds are refreshed in the background from Jira. They then show "Last agent … result unknown". Unlinked requests are left as they were.
- **Jira stays read-only.** This feature only reads issues; results are posted to Discord as before and never copied into Jira comments.

Requests that never got a request ID (delivery timed out or failed before the connector answered) are not linked. A Discord or database failure here is logged and never fails the prompt.

## Daily agent digest

Once a day, at `SWARM_DIGEST_TIME` (default `18:00`) in `SWARM_DIGEST_TIMEZONE` (default `Europe/Ljubljana`, an IANA id), the backend posts one silent message per project to its `#agents` channel, listing what each agent did. `SWARM_DIGEST_ENABLED=false` turns it off. The values come from the environment or `.env`; `Swarm:Digest:Time`, `Swarm:Digest:TimeZone` and `Swarm:Digest:Enabled` in appsettings are the fallback. A malformed time or an unknown explicit time zone stops startup. If the host has no time-zone data, the default zone falls back to UTC.

**Window.** The digest for day D covers the 24 hours before D's digest time, from the previous day's digest time. With the default, that is 18:00 yesterday to 18:00 today, so consecutive digests never overlap or leave a gap. Daylight-saving days are 23 or 25 hours long. A digest time skipped by the spring change runs one hour later.

**Content.** Each project gets one embed, or a few when it is long, with one block per agent session. The block shows the session name, owner, harness and the latest model used. It counts the requests the session received, from people (`agent.submit`) and from agents (`agent.delegate`), as ✅ completed, ❌ failed, interrupted or lost, and ⏳ still open. It quotes the first line of up to three prompts (90 characters, Markdown and mentions neutralized), each linking to the Discord channel or thread it came from. It lists agent-to-agent handoffs the session sent, as `A → B` with their outcomes, and the Jira issues it created or updated, with links. Result notifications (`agent.result`) are not counted. A request belongs to the project of the session that received it, a handoff to the project of the session that sent it, and a Jira change to the project whose Jira it changed. Lists are capped (3 excerpts, 4 handoff targets, 6 issues per agent, then "…and N more"). The message respects Discord's limits: 4096 characters per description, 6000 per message and 10 embeds per message. It uses at most three messages; agents past that are summarized in one line. Messages use `SuppressNotifications` and allow no mentions.

**Storage.** `IssueTouch` records every create or update made through the `initiative_*`/`work_item_*` tools: project, session, Jira key, the summary and link at that time, the action (`create`/`update`) and the time. Reads, lists and `*_thread` calls are not recorded. A failure to record never fails the Jira write. `WorkRequest.DiscordChannelID` stores the channel or thread each request came from; older requests have none and show no link. `ProjectDigest` keeps the last posted day per project and its first message id.

**Exactly once per day.** Before posting, the digest atomically claims the day in `ProjectDigest`. Restarts, catch-up runs and a second worker therefore never post a day twice. If Discord fails before any part of the digest is posted, the claim is released and the worker retries after 15 minutes. Once a part is posted, the day is never posted again. A backend that was down at digest time posts the most recent due day when it starts; older missed days are skipped. Days without activity post nothing and create no `#agents` channel. Projects without a saved Discord category get no digest. The worker sleeps until the next digest time, waking at least hourly.

**`/digest [date]`** shows the same digest privately, on demand: `date` is `YYYY-MM-DD`, `today` (the default) or `yesterday`. Before today's digest time, "today" shows the window so far. The project is the one owning the channel: a saved project channel such as `#jira` or `#agents` (or that channel's thread), or any channel or thread under the project's category. Only active Members of the project's server may use it, as with `/track`.

## Document storage behavior

There are five document tools: create, get, update, delete and list. Lists search literal title substrings, return summaries, order by ID, and accept `after_id` for the next page (`nextAfterId`). Total counts include all matches, independent of the current page. Pages contain at most twenty items. Get reads the full Markdown.

Updates and deletes require `expected_version` from the last read. A mismatch returns `version_conflict_read_again`; the agent must reread and reconcile instead of blindly overwriting. Omitted update fields remain unchanged.

Documents retain immutable revisions, including author member/session. Deletes mark DeletedAt and preserve history. Markdown is limited to 8000 characters and titles to 200 to keep responses inside the shared socket frame.

Writes are never replayed automatically. A lost response can mean the database or Jira committed: `workspace_delivery_unknown_read_before_retry` tells the agent to inspect current state before deciding whether to repeat an action. Exactly-once creation across uncertain delivery is not provided.

## Verification

Run `dotnet run --project Backend/Swarm.Server.Tests` for schema, startup idempotency, document CRUD, version conflicts, revisions, pagination, literal search and project authorization checks, plus the Jira client, ADF conversion and tool mapping. The same run covers issue threads: forum posts, `/track`, in-place embed edits, tags and their limits, webhook signatures and deliveries, Jira deletion, Discord outages, the legacy-table migration and `/setup-project jira-project`. Digest checks cover scheduling in the configured zone (daylight saving included), configuration parsing, grouping and counts, Jira touch recording, skipped empty days, no double post after a restart, retry after a Discord failure, embed limits and truncation, and `/digest` project and membership checks; posts go to an in-memory fake. `JiraMentionChecks` cover Jira-aware prompts: context only in issue threads (forum posts and `/track`ed threads), Epic hints, the Jira-down fallback, length limits with long prompts and long reply quotes, the WorkRequest link, the agent field with two agents finishing in turn, webhook and tool re-renders keeping it, and restart recovery. `QuestionChecks` cover ask-and-wait: posting to the request's thread, the `#agents` fallback and `no_channel_for_question`, validation, answers by button, modal and reply, refusals for non-members and Solo sessions, first-answer-wins under concurrency, expiry, the open-question limit, offline answers delivered on reconnect (once), refused deliveries retried, failed posts cleaned up, component custom IDs and module wiring, and the Question table rebuild. The tests use disposable SQLite files, an in-memory fake Jira (`FakeJira`, realistic REST v3 payloads) and an in-memory fake Discord (`FakeIssueDiscord`); they never contact a real Jira site or Discord. Connector tests exercise all fifteen workspace tools, the agent-to-agent tools and `discord_ask_question` (answered through a test endpoint, resuming the session) over stdio MCP and the shared authenticated WebSocket against the same fakes.
