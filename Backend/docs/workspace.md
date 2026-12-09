# Workspace storage, Jira and Discord handoff

Initiatives and work items live in **Jira Cloud**. Each Swarm project maps to one Jira project on the single configured site: an initiative is an Epic in that project, a work item is any other issue (Bug, Story, Task…), and linking a work item to an initiative sets the Epic as its parent. Agents keep using the Swarm `initiative_*` and `work_item_*` MCP tools; the backend forwards them to Jira. Versioned **documents** stay in Swarm's SQLite database and are published to Discord as before.

The old tracker tables (Initiative, WorkItem, WorkItemLink, WorkItemEvent and the WorkItemOverview view) still exist so existing databases keep starting, but nothing writes them any more. A later migration drops them.

## Jira setup

Set three values in the environment or the nearest `.env` (loaded the same way as `DISCORD_TOKEN`):

```dotenv
JIRA_BASE_URL=https://your-site.atlassian.net
JIRA_EMAIL=bot-account@example.com
JIRA_API_TOKEN=...   # https://id.atlassian.com/manage-profile/security/api-tokens
```

`Jira:BaseUrl`, `Jira:Email` and `Jira:ApiToken` in appsettings take precedence when set. The backend uses the Jira Cloud REST API v3 with basic authentication (email + API token), so issues are created and edited as that Atlassian account; it needs Browse, Create, Edit and Transition permissions in the mapped projects. If any value is missing the backend still starts, documents and Discord work normally, and the initiative/work-item tools return `jira_not_configured`.

Then map each Swarm project to its Jira project key with `JiraProjectKey` in the project configuration (see below). The key is stored in `Project.JiraProjectKey`; projects without one return `jira_project_not_configured`. Like `RepositoryUrl`, omitting the setting later keeps the stored key.

## Diagram coverage

Before this change, eight of the nineteen tables in `Paperwork/Database.drawio.xml` existed: User, Member, Server, Machine, Harness, Session, WorkRequest, RequestEvent. MachineCredential is an additional authentication table.

`WorkspaceSchema` adds all eleven missing tables: Project, Channel, Thread, Initiative, WorkItem, WorkItemLink, WorkItemEvent, Document, DocumentRevision, DocumentMessage, Question. Startup applies the additions transactionally and can run repeatedly against an existing database. It also adds the nullable `Project.JiraProjectKey` column to existing databases.

Compatibility choices:

- Existing sessions keep their free-text `ProjectId` and user ownership. `WorkspaceProjectID` and `OwnerMemberID` add relational bindings without breaking the connector protocol. SQLite treats `ProjectId` and `ProjectID` as the same column name, so the extra name is necessary.
- WorkRequest keeps RequesterUserID and Status, adding RequesterMemberID and CreatedAt. Harness keeps Name rather than the diagram's Type. Session keeps SessionName rather than Name. Existing RequestEvent output/error fields remain.
- Discord category, channel, thread and message references are nullable where creation must work before Discord publishing. No fake Discord identifiers or threads are generated.
- Version and UpdatedAt columns support safe edits; Project.Key binds the connector's project label to a provisioned project.
- The existing WorkRequest ThreadID/WorkItemID columns still lack foreign-key declarations on legacy databases. They are not written by these tools. Question, links, and Discord publishing tables are schema foundations, not newly exposed tools.

## Discord integration points

Document writes commit before Discord side effects. Documents have a nullable unique ThreadID reference. When the project's `docs` channel is mapped, the Discord publisher creates a thread, attaches it to the document and sends a create/update summary. Deletes archive the linked thread and mark the database mapping deleted. Initiative and work-item changes are not published to Discord (a later change adds one Discord thread per Jira issue). DocumentRevision.PublishState starts as `pending`; publishing sends versioned Markdown parts, records each DiscordMessage in DocumentMessage and then marks the revision published. Soft deletes preserve document revisions and work-item events for later archival.

Use `/setup-project` to create and persist a category and the standard initiative, issue, feature, PR, docs and stats channels. Use `/clean-project` with the project key to delete the mapped channels followed by their category. It also clears the Discord IDs from project records and detaches tracked items from deleted threads while preserving their workspace history.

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

Use that exact `Key` with `swarm connect --project swarm`. Startup creates the Server/Project and grants the configured users active Member rows. This provisioning is additive: removing an ID from configuration does not revoke existing membership. To revoke it, set that member's LeftAt in the database and remove the configuration grant so startup does not reactivate it. All active members of the same server can use that server's projects; project-specific roles/invitations are not implemented. `/setup-project` also creates the same project/Channel records directly in Discord and `/clean-project` deletes the project's mapped channels and category.

The same membership gates Discord prompts to Swarm-mode sessions: `/agent` (and every `AgentRouter` delivery) accepts prompts from the session owner or from an active member of the session's project server. A Swarm session whose label isn't provisioned, or whose owner isn't an active member, is owner only. Solo sessions are always owner only.

Every workspace call checks the attached session's paired owner against current database membership. It never trusts project, author or session overrides from a tool. Existing session registration and Discord tools continue working for labels that are not provisioned, but workspace tools return `project_unavailable_or_not_allowed` for them.

## Jira tracker tools

There are eight Jira-backed tools: create, get, update and list for initiatives and work items. There are no delete tools because Jira deletes are permanent; people delete issues in Jira. All of them address issues by Jira key (`SWARM-12`). A key from another Jira project, an issue moved out of the mapped project, or an unknown key returns `item_not_found`. An Epic used with a work-item tool returns `is_an_initiative`; a non-Epic used with an initiative tool returns `not_an_initiative`.

- **Create.** Initiatives use the project's Epic type (hierarchy level 1). Work items take `type`, any non-subtask, non-Epic type the project offers (`createmeta`), matched case-insensitively, default `Task`. An invalid type returns `invalid_issue_type: '<type>' is not available in SWARM; valid types: Task, Bug, Story`. `initiative_key` must be an Epic in the same project (`initiative_unavailable_in_project`). Labels and priority names pass through to Jira. New issues start in the workflow's initial status.
- **Get** returns `key`, `summary`, `descriptionMarkdown`, `type`, `status`, `statusCategory` (To Do / In Progress / Done), `labels`, `priority`, `parent` (`key`, `summary`, `type`), `assignee` (display name), `created`, `updated` and the browse `url`. Descriptions longer than 8000 characters are cut so the reply fits the socket frame (`descriptionTruncated: true`).
- **Update.** Omitted fields stay unchanged; `labels` replaces the whole set; an empty `description_markdown` clears the description; `clear_initiative` removes the parent epic. `status` is the target status name. The backend reads the issue's transitions and uses the one whose target status matches, case-insensitively. If there is no match it returns `invalid_status: SWARM-12 can move from To Do to: In Progress, In Review, Done` and changes nothing. There is no `expected_version`: Jira has no version field, so edits apply directly. Tool descriptions tell agents to reread when others may have edited the issue and to move an issue to a done status only after the user agrees. Jira does not check that conversation.
- **List** runs JQL scoped to the project (`issuetype = <Epic>` for initiatives, `issuetype != <Epic>` for work items) with optional `type`, `status`, `initiative_key` (`parent = …`) and `open_only` (`statusCategory != Done`) filters, newest first. `query` becomes `summary ~ "…"`, Jira's word search rather than a literal substring match. JQL and search operators are stripped, so query text cannot change the JQL. Paging uses Jira's `nextPageToken`: pass it back as `page_token`. Lists have no total count and omit descriptions.

Description Markdown is converted to and from Atlassian Document Format (`Jira/AdfMarkdown.cs`). Supported: paragraphs, headings, bullet and ordered lists (nested by indentation), fenced code blocks with language, block quotes, rules, hard line breaks, bold, italic, strikethrough, inline code and links. Markdown tables, images, HTML and reference links are sent as plain text. Jira-authored tables, panels, media, mentions, emoji, dates and smart links come back as readable approximations, and saving that Markdown again does not recreate those ADF nodes.

Errors: `jira_not_configured`, `jira_project_not_configured`, `jira_project_not_found`, `jira_epic_type_unavailable`, `jira_unauthorized` (bad email/token), `jira_forbidden`, `jira_rejected_request` (Jira 400 with its field messages), `jira_rate_limited`, `jira_unavailable` (network, timeout or 5xx), `invalid_issue_type`, `invalid_status`, `initiative_unavailable_in_project`, `item_not_found` and `invalid_workspace_request`. A detail, when present, follows the code after `: `.

## Document storage behavior

There are five document tools: create, get, update, delete and list. Lists search literal title substrings, return summaries, order by ID, and accept `after_id` for the next page (`nextAfterId`). Total counts include all matches, independent of the current page. Pages contain at most twenty items. Get reads the full Markdown.

Updates and deletes require `expected_version` from the last read. A mismatch returns `version_conflict_read_again`; the agent must reread and reconcile instead of blindly overwriting. Omitted update fields remain unchanged.

Documents retain immutable revisions, including author member/session. Deletes mark DeletedAt and preserve history. Markdown is limited to 8000 characters and titles to 200 to keep responses inside the shared socket frame.

Writes are never replayed automatically. A lost response can mean the database or Jira committed: `workspace_delivery_unknown_read_before_retry` tells the agent to inspect current state before deciding whether to repeat an action. Exactly-once creation across uncertain delivery is not provided.

## Verification

Run `dotnet run --project Backend/Swarm.Server.Tests` for schema, startup idempotency, document CRUD, version conflicts, revisions, pagination, literal search and project authorization checks, plus the Jira client, ADF conversion and tool mapping. The tests use disposable SQLite files and an in-memory fake Jira (`FakeJira`, realistic REST v3 payloads); they never contact a real Jira site. Connector tests exercise all thirteen tools over stdio MCP and the shared authenticated WebSocket against the same fake.
