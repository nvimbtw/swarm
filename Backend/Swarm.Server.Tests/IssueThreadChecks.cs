using System.Text;
using System.Text.Json;
using DiscordBot.Commands;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;
using Swarm.Server.Controllers;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

/// <summary>
/// Jira issue threads (#jira forum posts, /track, embeds, tags, webhooks) against FakeJira and
/// FakeIssueDiscord only. Nothing reaches a real Jira site or Discord.
/// </summary>
static class IssueThreadChecks
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const ulong Member = 1001, Stranger = 2002;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static async Task<WorkspaceException> Reject(string code, Func<Task> operation)
    {
        try { await operation(); }
        catch (WorkspaceException error) when (error.Code == code) { return error; }
        throw new Exception("Expected rejection: " + code);
    }

    public static async Task RunAsync(ApplicationCommandService<ApplicationCommandContext, AutocompleteInteractionContext> commands)
    {
        await MigrationAsync();
        await SetupProjectAsync(commands);
        WebhookSignature();
        await ThreadsAsync();
        Console.WriteLine("Jira issue thread, forum tag, /track, webhook, migration and /setup-project checks passed.");
    }

    /// <summary>An existing database loses the old tracker tables; Documents and Questions keep working.</summary>
    private static async Task MigrationAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        var initializer = new CreateDatabase(database);
        await initializer.InitializeAsync();
        // Recreate what #27 and earlier left behind: the legacy tables, their indexes and view, with rows.
        await Execute(database, """
            CREATE TABLE Initiative (
                ID INTEGER PRIMARY KEY, ProjectID INTEGER NOT NULL REFERENCES Project(ID),
                ThreadID INTEGER UNIQUE REFERENCES Thread(ID), Title TEXT NOT NULL, BriefMarkdown TEXT NOT NULL,
                CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL, DeletedAt TEXT, Version INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE WorkItem (
                ID INTEGER PRIMARY KEY, ProjectID INTEGER NOT NULL REFERENCES Project(ID),
                InitiativeID INTEGER REFERENCES Initiative(ID), ThreadID INTEGER UNIQUE REFERENCES Thread(ID),
                OwnerMemberID INTEGER REFERENCES Member(ID), Type TEXT NOT NULL CHECK(Type IN ('issue','feature')),
                Status TEXT NOT NULL CHECK(Status IN ('open','in-progress','verification','closed')),
                Title TEXT NOT NULL, BriefMarkdown TEXT NOT NULL, Priority INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL, DeletedAt TEXT, Version INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE WorkItemLink (
                FromItemID INTEGER NOT NULL REFERENCES WorkItem(ID), ToItemID INTEGER NOT NULL REFERENCES WorkItem(ID),
                Kind TEXT NOT NULL, PRIMARY KEY(FromItemID, ToItemID, Kind), CHECK(FromItemID <> ToItemID));
            CREATE TABLE WorkItemEvent (
                ID INTEGER PRIMARY KEY, WorkItemID INTEGER NOT NULL REFERENCES WorkItem(ID),
                ActorMemberID INTEGER NOT NULL REFERENCES Member(ID), ActorSessionID TEXT REFERENCES Session(ID),
                Kind TEXT NOT NULL, OldStatus TEXT, NewStatus TEXT, Summary TEXT NOT NULL,
                ApprovalMemberID INTEGER REFERENCES Member(ID), ApprovalReference TEXT, CreatedAt TEXT NOT NULL);
            CREATE INDEX IX_WorkItem_Project ON WorkItem(ProjectID, DeletedAt, Status, ID);
            CREATE INDEX IX_Initiative_Project ON Initiative(ProjectID, DeletedAt, ID);
            CREATE VIEW WorkItemOverview AS SELECT w.*, i.Title AS InitiativeTitle FROM WorkItem w
                LEFT JOIN Initiative i ON i.ID=w.InitiativeID AND i.DeletedAt IS NULL;

            INSERT INTO "User" (ID, DiscordUserID, Name) VALUES (1, 'u', 'U');
            INSERT INTO Server (ID, DiscordGuildID, Name) VALUES (1, 'g', 'G');
            INSERT INTO Member (ID, UserID, ServerID, DisplayName) VALUES (1, 1, 1, 'U');
            INSERT INTO Machine (ID, OwnerUserID, ClientMachineKey, Name) VALUES (1, 1, 'm', 'M');
            INSERT INTO Harness (ID, Name) VALUES (1, 'codex');
            INSERT INTO Session (ID, OwnerUserID, MachineID, HarnessID, SessionName, ProjectId, Control,
                WorkspacePath, Mode, ConnectionState, ActivityState)
            VALUES ('s', 1, 1, 1, 'S', 'p', 0, '', 'solo', 'disconnected', 'idle');
            INSERT INTO WorkRequest (ID, TargetSessionID, RequesterUserID, Kind, DeliveryMode, Prompt, Status)
            VALUES ('r', 's', 1, 'agent.submit', 'queue', 'P', 'completed');
            INSERT INTO Project (ID, ServerID, Key, Name) VALUES (1, 1, 'p', 'P');
            INSERT INTO Channel (ID, ProjectID, DiscordChannelID, Name, Type) VALUES (1, 1, '10', 'issues', 'issue');
            INSERT INTO Thread (ID, ChannelID, DiscordThreadID, Title, CreatedAt) VALUES
                (1, 1, '11', 'Old work item', 'now'), (2, 1, '12', 'Design doc', 'now');
            INSERT INTO Initiative (ID, ProjectID, Title, BriefMarkdown, CreatedAt, UpdatedAt) VALUES (1, 1, 'E', '', 'now', 'now');
            INSERT INTO WorkItem (ID, ProjectID, InitiativeID, ThreadID, Type, Status, Title, BriefMarkdown, CreatedAt, UpdatedAt)
            VALUES (1, 1, 1, 1, 'issue', 'open', 'A', '', 'now', 'now'), (2, 1, 1, NULL, 'feature', 'open', 'B', '', 'now', 'now');
            INSERT INTO WorkItemLink (FromItemID, ToItemID, Kind) VALUES (1, 2, 'blocks');
            INSERT INTO WorkItemEvent (WorkItemID, ActorMemberID, Kind, Summary, CreatedAt) VALUES (1, 1, 'created', 'x', 'now');
            INSERT INTO Question (SessionID, RequestID, ThreadID, DiscordChannelID, Text, State, CreatedAt, ExpiresAt)
                VALUES ('s', 'r', 1, '11', 'Which port?', 'open', 'now', 'now');
            INSERT INTO Document (ID, ProjectID, ThreadID, Title, CreatedAt, UpdatedAt) VALUES (1, 1, 2, 'Design', 'now', 'now');
            INSERT INTO DocumentRevision (DocumentID, RevisionNo, Markdown, AuthorMemberID, CreatedAt) VALUES (1, 1, '# D', 1, 'now');
            INSERT INTO DocumentMessage (DocumentID, RevisionNo, PartIndex, DiscordMessageID, PublishedAt) VALUES (1, 1, 0, '13', 'now');
            """);

        await initializer.InitializeAsync();
        Check(await Scalar(database, """
            SELECT COUNT(*) FROM sqlite_master WHERE name IN
            ('Initiative','WorkItem','WorkItemLink','WorkItemEvent','WorkItemOverview','IX_WorkItem_Project','IX_Initiative_Project');
            """) == 0, "The migration drops the legacy tracker tables, indexes and view");
        Check(await Scalar(database, "SELECT COUNT(*) FROM Question q JOIN Thread t ON t.ID=q.ThreadID WHERE q.Text='Which port?';") == 1,
            "Questions and the threads they reference survive the migration");
        Check(await Scalar(database, """
            SELECT COUNT(*) FROM Document d JOIN Thread t ON t.ID=d.ThreadID
            JOIN DocumentRevision r ON r.DocumentID=d.ID JOIN DocumentMessage m ON m.DocumentID=d.ID WHERE d.Title='Design';
            """) == 1, "Documents, their revisions, messages and threads survive the migration");
        Check(await Scalar(database, "SELECT COUNT(*) FROM pragma_foreign_key_check;") == 0, "No broken foreign keys after the drop");
        Check(await Scalar(database, "SELECT COUNT(*) FROM sqlite_master WHERE name='IssueThread';") == 1, "IssueThread exists");
        await initializer.InitializeAsync();
        Check(await Scalar(database, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('Initiative','WorkItem');") == 0,
            "Startup never recreates the legacy tables");
    }

    /// <summary>/setup-project jira-project: the option exists, is validated, saved and kept on re-runs.</summary>
    private static async Task SetupProjectAsync(
        ApplicationCommandService<ApplicationCommandContext, AutocompleteInteractionContext> commands)
    {
        var setup = commands.GetCommands().OfType<SlashCommandInfo<ApplicationCommandContext>>()
            .Single(command => command.Name == "setup-project");
        Check(setup.Parameters.Any(parameter => parameter.Name == "jira-project"), "/setup-project has a jira-project option");
        var track = commands.GetCommands().OfType<SlashCommandInfo<ApplicationCommandContext>>().Single(c => c.Name == "track");
        Check(track.Parameters.Single().Name == "key", "/track takes a key");
        Check(ProjectProvisioning.NormalizeJiraProjectKey(" swarm ") == "SWARM" &&
            ProjectProvisioning.NormalizeJiraProjectKey("not a key") is null &&
            ProjectProvisioning.NormalizeJiraProjectKey(null) is null, "Jira project keys are validated and upper-cased");
        Check(SetupProject.Channels.Any(c => c is { Name: "jira", Type: "jira", DiscordType: NetCord.ChannelType.ForumGuildChannel }) &&
            !SetupProject.Channels.Any(c => c.Name is "issues" or "features") &&
            SetupProject.Channels.Select(c => c.Name).Intersect(["prs", "docs", "stats"]).Count() == 3,
            "/setup-project creates a #jira forum instead of #issues and #features");

        using var fixture = new TestDatabase();
        await new CreateDatabase(fixture.Database).InitializeAsync();
        await Execute(fixture.Database, "INSERT INTO Server (DiscordGuildID, Name) VALUES ('1', 'Guild');");
        async Task Upsert(string category, string? jira, long serverId = 1)
        {
            await using var connection = fixture.Database.CreateConnection();
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = SetupProject.UpsertProjectSql;
            foreach (var (name, value) in new (string, object?)[] { ("$server", serverId), ("$key", "swarm"), ("$name", "Swarm"),
                ("$category", category), ("$repository", null), ("$jira", jira) })
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
        await Upsert("500", "SWARM");
        await Upsert("501", null);
        Check(await Scalar(fixture.Database, "SELECT COUNT(*) FROM Project WHERE Key='swarm' AND JiraProjectKey='SWARM' AND DiscordCategoryID='501';") == 1,
            "/setup-project saves jira-project and a re-run without it keeps the key");
        await Upsert("502", "OTHER");
        Check(await Scalar(fixture.Database, "SELECT COUNT(*) FROM Project WHERE JiraProjectKey='OTHER';") == 1,
            "/setup-project jira-project replaces the key when given");
        await Execute(fixture.Database, "INSERT INTO Server (DiscordGuildID, Name) VALUES ('2', 'Other Guild');");
        await Upsert("503", "WRONG", 2);
        Check(await Scalar(fixture.Database, "SELECT COUNT(*) FROM Project WHERE Key='swarm' AND JiraProjectKey='OTHER' AND DiscordCategoryID='502';") == 1,
            "/setup-project cannot overwrite a project belonging to another server");
    }

    private static void WebhookSignature()
    {
        // Atlassian's documented example.
        Check(JiraWebhookSignature.Sign("It's a Secret to Everybody", Encoding.UTF8.GetBytes("Hello World!")) ==
            "sha256=a4771c39fbe90f317c7824e83ddef3caae9cb3d976c214ace1f2937e133263c9", "Signatures match Atlassian's example");
        var options = new JiraWebhookOptions("It's a Secret to Everybody");
        var body = Encoding.UTF8.GetBytes("Hello World!");
        Check(JiraWebhookSignature.Verify(options, body,
            "sha256=a4771c39fbe90f317c7824e83ddef3caae9cb3d976c214ace1f2937e133263c9") == WebhookVerdict.Accepted,
            "A valid signature is accepted");
        Check(JiraWebhookSignature.Verify(options, body,
            "SHA256=A4771C39FBE90F317C7824E83DDEF3CAAE9CB3D976C214ACE1F2937E133263C9") == WebhookVerdict.Accepted,
            "Method and hex case do not matter");
        Check(JiraWebhookSignature.Verify(options, Encoding.UTF8.GetBytes("Hello World?"),
            "sha256=a4771c39fbe90f317c7824e83ddef3caae9cb3d976c214ace1f2937e133263c9") == WebhookVerdict.BadSignature,
            "A changed body is rejected");
        Check(JiraWebhookSignature.Verify(options, body, "sha1=0a4d55a8d778e5022fab701977c5d840bbc486d0") == WebhookVerdict.BadSignature &&
            JiraWebhookSignature.Verify(options, body, "sha256=zz") == WebhookVerdict.BadSignature &&
            JiraWebhookSignature.Verify(options, body, "It's a Secret to Everybody") == WebhookVerdict.BadSignature,
            "Other methods, malformed signatures and a bare secret are rejected");
        Check(JiraWebhookSignature.Verify(options, body, null) == WebhookVerdict.MissingSignature, "A missing signature is rejected");
        Check(JiraWebhookSignature.Verify(new JiraWebhookOptions(null), body, "sha256=00") == WebhookVerdict.NotConfigured,
            "Without JIRA_WEBHOOK_SECRET nothing is accepted");
    }

    private static async Task ThreadsAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1",
            ["Workspace:Projects:0:JiraProjectKey"] = FakeJira.Project,
            ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
            ["Workspace:Projects:0:MemberDiscordIds:0"] = Member.ToString(),
            // Same Jira project, another guild, no Discord category and no forum.
            ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "2",
            ["Workspace:Projects:1:JiraProjectKey"] = FakeJira.Project,
            ["Workspace:Projects:1:MemberDiscordIds:0"] = Member.ToString()
        }).Build());

        var registry = new SessionRegistry(new SessionRepository(database));
        var connection = Guid.NewGuid();
        Guid session = Guid.NewGuid(), betaSession = Guid.NewGuid();
        await registry.RegisterAsync(connection, new(Member.ToString(), "machine", "Laptop"), new(session, "Agent", "alpha", "codex", "solo"));
        await registry.RegisterAsync(connection, new(Member.ToString(), "machine", "Laptop"), new(betaSession, "Agent", "beta", "codex", "solo"));
        var jira = new FakeJira();
        var client = jira.Client();
        var discord = new FakeIssueDiscord();
        var threads = new IssueThreadService(database, client, discord, NullLogger<IssueThreadService>.Instance);
        var service = new WorkspaceService(registry, new WorkspaceRepository(database), new JiraTracker(database, client, threads));

        async Task<JsonElement> Call(string entity, string action, WorkspaceRequest request) =>
            JsonSerializer.SerializeToElement(await service.ExecuteAsync(connection, $"workspace.{entity}.{action}", request, default), JsonOptions);
        Task<TrackReply> Track(ulong channel, string key, ulong user = Member) =>
            threads.TrackAsync(FakeIssueDiscord.Guild, channel, user, key, default);
        Task<long> Count(string sql) => Scalar(database, sql);
        IssueEmbed EmbedOf(ulong thread) => discord.Embeds.Where(e => e.Key.Channel == thread).Single().Value;
        string Field(IssueEmbed embed, string name) => embed.Fields.Single(f => f.Name == name).Value;

        // Both creation tools publish immediately, even without Jira webhook delivery.
        var epic = (await Call("initiative", "create", new(session, Summary: "Agent collaboration"))).GetProperty("item");
        string epicKey = epic.GetProperty("key").GetString()!;
        var task = (await Call("work_item", "create", new(session, Summary: "Search features", InitiativeKey: epicKey,
            DescriptionMarkdown: "## Scope\n\n- Filter results", Labels: ["size:s"]))).GetProperty("item");
        string taskKey = task.GetProperty("key").GetString()!;
        Check(discord.Count("create-post") == 2 && await Count("SELECT COUNT(*) FROM IssueThread;") == 2,
            "Creating an Epic and a task automatically posts both");
        Check(!task.TryGetProperty("jiraId", out _), "The Jira issue id stays internal");

        // 1. The thread tool finds the automatic post in the forum created on first use.
        await Reject("invalid_workspace_request", () => Call("work_item", "thread", new(session, Key: taskKey, Summary: "x")));
        await Reject("is_an_initiative", () => Call("work_item", "thread", new(session, Key: epicKey)));
        var created = (await Call("work_item", "thread", new(session, Key: taskKey))).GetProperty("thread");
        ulong post = ulong.Parse(created.GetProperty("threadId").GetString()!);
        ulong forum = discord.Channels[post].ParentId!.Value;
        Check(!created.GetProperty("created").GetBoolean() && created.GetProperty("forumPost").GetBoolean() &&
            created.GetProperty("url").GetString() == $"https://discord.com/channels/1/{post}", "The tool returns the automatic forum post");
        Check(discord.Channels[forum] is { Kind: IssueChannelKind.Forum, Name: "jira", ParentId: FakeIssueDiscord.Category },
            "A project without a #jira forum gets one in its saved category");
        Check(await Count($"SELECT COUNT(*) FROM Channel WHERE Type='jira' AND Name='jira' AND DiscordChannelID='{forum}';") == 1,
            "The forum is saved as the project's 'jira' channel");
        var embed = EmbedOf(post);
        Check(embed.Description == "## Scope\n\n- Filter results", "The starter shows the issue body after a thread lookup");
        Check(embed.Title == $"{taskKey}: Search features" && embed.Url == $"{FakeJira.BaseUrl}/browse/{taskKey}" &&
            Field(embed, "Status") == "To Do" && Field(embed, "Type") == "Task" && Field(embed, "Assignee") == "Mia Krystof" &&
            Field(embed, "Labels") == "`size:s`" && Field(embed, "Epic") == $"{epicKey}: Agent collaboration",
            "The starter embed shows key, summary, status, type, assignee, labels, epic and the Jira link");
        Check(discord.Channels[post].Name == $"{taskKey}: Search features" &&
            discord.TagNames(post).SequenceEqual(["To Do", "Task"]), "The post is named after the issue and tagged with status and type");
        Check(await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{taskKey}' AND JiraIssueID IS NOT NULL AND EmbedMessageID='{post}';") == 1,
            "The link stores the key, Jira issue id and embed message");

        // 2. Asking again returns the same post: one thread per issue.
        var again = (await Call("work_item", "thread", new(session, Key: taskKey))).GetProperty("thread");
        Check(!again.GetProperty("created").GetBoolean() && again.GetProperty("threadId").GetString() == post.ToString() &&
            discord.Count("create-post") == 2, "An issue's thread is returned, never duplicated");
        var epicPost = (await Call("initiative", "thread", new(session, Key: epicKey))).GetProperty("thread");
        Check(!epicPost.GetProperty("created").GetBoolean() && discord.TagNames(ulong.Parse(epicPost.GetProperty("threadId").GetString()!))
            .SequenceEqual(["To Do", "Epic"]) && discord.Count("create-forum") == 1, "Epics get posts in the same forum");

        // 3. /track in a normal channel links to the existing post.
        var reply = await Track(FakeIssueDiscord.General, taskKey.ToLowerInvariant());
        Check(!reply.Private && reply.Message.Contains($"/{post}") && reply.Message.Contains("already has a thread") &&
            discord.Count("create-post") == 2, "/track in a channel replies with the existing post");

        // 4. A tool write edits the embed in place and moves the status tag.
        int sendsBefore = discord.Count("send");
        await Call("work_item", "update", new(session, Key: taskKey, Status: "In Progress", Labels: ["size:m", "area:search"]));
        embed = EmbedOf(post);
        Check(Field(embed, "Status") == "In Progress" && Field(embed, "Labels") == "`size:m`, `area:search`" &&
            embed.Color == IssueEmbed.InProgressColor && discord.Embeds.Count(e => e.Key.Channel == post) == 1 &&
            discord.Count("send") == sendsBefore, "Tool writes edit the embed in place, never repost it");
        Check(discord.TagNames(post).SequenceEqual(["In Progress", "Task"]), "The status tag follows the Jira status");
        Check(discord.Tags[forum].Select(t => t.Name).SequenceEqual(["To Do", "Epic", "Task", "In Progress"]),
            "Missing tags are created on demand");

        // 5. A change made directly in Jira arrives by webhook and updates the embed and the post title.
        await client.EditIssueAsync(taskKey, new() { ["summary"] = "Search with filters" }, null, default);
        var queue = new JiraWebhookQueue();
        var secret = new JiraWebhookOptions("webhook-test-secret");
        async Task<(int Status, JiraWebhookEvent? Queued)> Deliver(string payload, string? signature, JiraWebhookOptions? options = null)
        {
            var controller = new JiraWebhookController(options ?? secret, queue, NullLogger<JiraWebhookController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
            };
            controller.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
            if (signature is not null) controller.Request.Headers[JiraWebhookSignature.Header] = signature;
            var result = await controller.Receive(default);
            int status = result switch { IStatusCodeActionResult coded => coded.StatusCode ?? 200, _ => 200 };
            return (status, queue.Reader.TryRead(out var queued) ? queued : null);
        }
        string Payload(string kind, JsonElement issue) => JsonSerializer.Serialize(new
        {
            timestamp = 1765270000000, webhookEvent = kind, issue_event_type_name = "issue_generic",
            user = new { accountId = "5b10", displayName = "Someone in Jira", accountType = "atlassian" },
            issue, changelog = new { id = "1", items = new[] { new { field = "summary", fieldtype = "jira" } } }
        });
        var jiraIssue = await client.GetIssueAsync(taskKey, default);
        string updated = Payload("jira:issue_updated", jiraIssue);
        Check((await Deliver(updated, "sha256=" + new string('0', 64))) is (401, null), "A wrong signature is rejected with 401");
        Check((await Deliver(updated, JiraWebhookSignature.Sign("another-secret", Encoding.UTF8.GetBytes(updated)))) is (401, null),
            "A signature made with another secret is rejected");
        Check((await Deliver(updated, null)) is (401, null), "A missing signature is rejected with 401");
        Check((await Deliver(updated, "sha256=00", new JiraWebhookOptions(""))) is (503, null),
            "Without a configured secret the endpoint refuses everything");
        Check(EmbedOf(post).Title.EndsWith("Search features"), "Rejected deliveries change nothing");
        string badJson = "{not json";
        Check((await Deliver(badJson, JiraWebhookSignature.Sign("webhook-test-secret", Encoding.UTF8.GetBytes(badJson)))).Status == 400,
            "Malformed bodies are rejected after authentication");
        string comment = """{"webhookEvent":"comment_created","comment":{"id":"1"}}""";
        Check((await Deliver(comment, JiraWebhookSignature.Sign("webhook-test-secret", Encoding.UTF8.GetBytes(comment)))) is (200, null),
            "Other events are acknowledged and ignored");
        var (status, delivery) = await Deliver(updated, JiraWebhookSignature.Sign("webhook-test-secret", Encoding.UTF8.GetBytes(updated)));
        Check(status == 200 && delivery is { Event: "jira:issue_updated" } && delivery.IssueKey == taskKey, "A signed delivery is accepted and queued");
        int editsBefore = discord.Count("edit");
        await threads.HandleWebhookAsync(delivery!, default);
        Check(EmbedOf(post).Title == $"{taskKey}: Search with filters" && discord.Count("edit") == editsBefore + 1 &&
            discord.Channels[post].Name == $"{taskKey}: Search with filters" && discord.Embeds.Count(e => e.Key.Channel == post) == 1,
            "A Jira webhook edits the embed in place and renames the post");
        // Retried deliveries re-read Jira, so replays are harmless.
        await threads.HandleWebhookAsync(delivery!, default);
        Check(EmbedOf(post).Title.EndsWith("Search with filters") && discord.Count("create-post") == 2, "Replays are idempotent");

        // 6. /track inside an existing thread links it there, pinned, with no tags; still one thread per issue.
        string bugKey = jira.SeedIssue("Fix filters", type: "Bug");
        reply = await Track(FakeIssueDiscord.ExistingThread, bugKey);
        var linkedEmbed = discord.Embeds.Single(e => e.Key.Channel == FakeIssueDiscord.ExistingThread);
        Check(!reply.Private && reply.Message.Contains("Now tracking") && linkedEmbed.Value.Title == $"{bugKey}: Fix filters" &&
            discord.Pins.Contains(linkedEmbed.Key) && discord.Channels[FakeIssueDiscord.ExistingThread].AppliedTags!.Count == 0 &&
            discord.Channels[FakeIssueDiscord.ExistingThread].Name == "planning",
            "/track in a thread links it, posts and pins the embed, and leaves its name and tags alone");
        Check(await Count($"SELECT COUNT(*) FROM Channel WHERE DiscordChannelID='{FakeIssueDiscord.General}' AND Type='text' AND Name='general';") == 1,
            "The thread's unregistered parent channel is registered to the project");
        reply = await Track(FakeIssueDiscord.General, bugKey);
        Check(reply.Message.Contains($"/{FakeIssueDiscord.ExistingThread}") && discord.Count("create-post") == 2,
            "/track in a channel finds the linked thread instead of creating a post");
        reply = await Track(FakeIssueDiscord.ExistingThread, taskKey);
        Check(reply.Private && reply.Message.Contains($"already tracks `{bugKey}`"), "A thread tracks only one issue");
        ulong other = discord.AddThread(FakeIssueDiscord.General, "another");
        reply = await Track(other, bugKey);
        Check(reply.Message.Contains("already has a thread") && reply.Message.Contains($"/{FakeIssueDiscord.ExistingThread}") &&
            !discord.Embeds.Keys.Any(k => k.Channel == other), "An issue never gets a second thread");
        reply = await Track(FakeIssueDiscord.ExistingThread, bugKey);
        Check(!reply.Private && reply.Message.Contains("already tracks"), "/track again in the same thread refreshes it");
        await Call("work_item", "update", new(session, Key: bugKey, Status: "Done"));
        Check(Field(discord.Embeds[linkedEmbed.Key], "Status") == "Done" && discord.Embeds[linkedEmbed.Key].Color == IssueEmbed.DoneColor &&
            discord.Channels[FakeIssueDiscord.ExistingThread].AppliedTags!.Count == 0, "Linked threads update in place without tags");
        var bugThread = (await Call("work_item", "thread", new(session, Key: bugKey))).GetProperty("thread");
        Check(bugThread.GetProperty("threadId").GetString() == FakeIssueDiscord.ExistingThread.ToString() &&
            !bugThread.GetProperty("forumPost").GetBoolean(), "The agent tool returns the linked thread too");

        // A delayed creation delivery must respect a manual link.
        await threads.HandleWebhookAsync(new("jira:issue_created", null, bugKey, null), default);
        Check(discord.Count("create-post") == 2, "A late creation webhook preserves /track");

        // 7. /track refusals are private.
        reply = await Track(FakeIssueDiscord.General, taskKey, Stranger);
        Check(reply.Private && reply.Message == "You're not an active member of project `alpha`.", "Non-members are refused privately");
        Check((await Track(FakeIssueDiscord.General, "12")).Private, "Invalid keys are refused");
        reply = await Track(FakeIssueDiscord.General, "NOPE-1");
        Check(reply.Private && reply.Message.Contains("No Swarm project in this server is linked to Jira project `NOPE`"),
            "Keys of unlinked Jira projects are refused");
        reply = await Track(FakeIssueDiscord.General, $"{FakeJira.Project}-404");
        Check(reply.Private && reply.Message.Contains("was not found"), "Unknown issues are refused");
        await Execute(database, "INSERT INTO Project (ServerID, Key, Name, JiraProjectKey) SELECT ID, 'gamma', 'Gamma', 'SWARM' FROM Server WHERE DiscordGuildID='1';");
        ulong elsewhere = 900;
        discord.Channels[elsewhere] = new(elsewhere, FakeIssueDiscord.Guild, IssueChannelKind.Text, "random");
        reply = await Track(elsewhere, taskKey);
        Check(reply.Private && reply.Message.Contains("several Swarm projects") && reply.Message.Contains("`gamma`"),
            "An ambiguous Jira project is refused outside the projects' channels");
        Check((await Track(FakeIssueDiscord.General, taskKey)).Message.Contains("already has a thread"),
            "The channel's own project wins when the Jira project is shared");
        await Execute(database, "DELETE FROM Project WHERE Key='gamma';");

        // 8. A Discord failure after the Jira write never fails the tool call; the next update repairs the embed.
        discord.Down = true;
        var written = (await Call("work_item", "update", new(session, Key: taskKey, Summary: "Search v2"))).GetProperty("item");
        Check(written.GetProperty("summary").GetString() == "Search v2", "The Jira write succeeds while Discord is down");
        await Reject("discord_unavailable", () => Call("work_item", "thread", new(session, Key: taskKey)));
        discord.Down = false;
        Check(EmbedOf(post).Title.EndsWith("Search with filters"), "The embed is stale while Discord was down");
        await Call("work_item", "update", new(session, Key: taskKey, Priority: "High"));
        Check(EmbedOf(post).Title == $"{taskKey}: Search v2", "The next update repairs the embed");
        // A deleted embed message is reposted once; a deleted thread is replaced by a new post.
        discord.Embeds.Remove((post, post));
        await Call("work_item", "update", new(session, Key: taskKey, Labels: []));
        var reposted = discord.Embeds.Single(e => e.Key.Channel == post);
        Check(Field(reposted.Value, "Labels") == "—" &&
            await Count($"SELECT COUNT(*) FROM IssueThread WHERE EmbedMessageID='{reposted.Key.Message}';") == 1,
            "A missing embed message is reposted and remembered");
        discord.Channels.Remove(post);
        await Call("work_item", "update", new(session, Key: taskKey, Labels: ["size:l"]));
        Check(await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{taskKey}';") == 0 &&
            await Count($"SELECT COUNT(*) FROM Thread WHERE DiscordThreadID='{post}' AND DeletedAt IS NOT NULL;") == 1,
            "A deleted thread is unlinked");
        var replacement = (await Call("work_item", "thread", new(session, Key: taskKey))).GetProperty("thread");
        post = ulong.Parse(replacement.GetProperty("threadId").GetString()!);
        Check(replacement.GetProperty("created").GetBoolean() && discord.Channels.ContainsKey(post), "A new post replaces a deleted one");

        // A signed direct creation, duplicate deliveries and a concurrent tool callback share a post.
        var directKey = jira.SeedIssue("Created directly in Jira");
        string longBody = new string('a', 9000);
        await client.EditIssueAsync(directKey, new() { ["description"] = AdfMarkdown.ToAdf(longBody) }, null, default);
        var directIssue = await client.GetIssueAsync(directKey, default);
        var body = Payload("jira:issue_created", directIssue);
        var accepted = await Deliver(body, JiraWebhookSignature.Sign("webhook-test-secret", Encoding.UTF8.GetBytes(body)));
        Check(accepted.Status == 200 && accepted.Queued is not null, "A signed create is queued");
        int before = discord.Count("create-post");
        await threads.HandleWebhookAsync(accepted.Queued!, default);
        Check(discord.Count("create-post") == before + 1, "A direct Jira create opens a post");
        var directItem = JiraTracker.ToItem(client, directIssue, full: true);
        var longEmbed = discord.Embeds.Values.Single(e => e.Title.StartsWith(directKey + ":"));
        Check(longEmbed.Description is { Length: <= 4096 } && longEmbed.AttachedDescription == longBody &&
            directItem.DescriptionMarkdown!.Length == JiraTracker.MaxDescription,
            "Discord gets the full text as an attachment when the inline preview is clipped");
        var large = IssueEmbed.From(directItem with { Labels = [new string('b', 1100)] },
            agents: new IssueEmbedField("Agent", new string('c', 1024)));
        Check(large.Title.Length + large.Footer.Length + large.Description!.Length +
            large.Fields.Sum(f => f.Name.Length + f.Value.Length) <= 6000, "Embed metadata shares Discord's text limit");
        await client.EditIssueAsync(directKey, new() { ["description"] = AdfMarkdown.ToAdf("Revised body") }, null, default);
        await threads.HandleWebhookAsync(new("jira:issue_updated", null, directKey, null), default);
        long alpha = await Count("SELECT ID FROM Project WHERE Key='alpha';");
        await Task.WhenAll(threads.HandleWebhookAsync(accepted.Queued!, default),
            threads.AfterWriteAsync(alpha, directItem, true, default));
        Check(discord.Count("create-post") == before + 1 &&
            await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{directKey}' AND ProjectID={alpha};") == 1,
            "A repeated webhook and the Swarm write share one post");
        Check(discord.Embeds.Values.Single(e => e.Title.StartsWith(directKey + ":")) is
            { Description: "Revised body", AttachedDescription: null }, "A delayed create never clobbers a newer edit");
        discord.Down = true;
        var retry = (await Call("work_item", "create", new(session, Summary: "Discord unavailable"))).GetProperty("item");
        discord.Down = false;
        string retryKey = retry.GetProperty("key").GetString()!;
        await threads.HandleWebhookAsync(new("jira:issue_created", null, retryKey, null), default);
        Check(await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{retryKey}';") == 1,
            "Jira creation succeeds during a Discord outage and the webhook repairs the missing post");

        // A stale event key must not send a post into the wrong project's forum.
        await Execute(database, """
            INSERT INTO Project (ServerID, Key, Name, JiraProjectKey, DiscordCategoryID)
            SELECT ID, 'other', 'Other', 'OTHER', '501' FROM Server WHERE DiscordGuildID='1';
            """);
        discord.Channels[501] = new(501, FakeIssueDiscord.Guild, IssueChannelKind.Category, "Other");
        string raceKey = jira.SeedIssue("Simultaneous creation");
        var raceItem = JiraTracker.ToItem(client, await client.GetIssueAsync(raceKey, default), full: true);
        var staleDelivery = new JiraWebhookEvent("jira:issue_created", raceItem.JiraId, "OTHER-1", null);
        before = discord.Count("create-post");
        await Task.WhenAll(Task.Run(() => threads.HandleWebhookAsync(staleDelivery, default)),
            Task.Run(() => threads.AfterWriteAsync(alpha, raceItem, true, default)));
        Check(discord.Count("create-post") == before + 1 &&
            await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{raceKey}' AND ProjectID={alpha};") == 1 &&
            await Count("SELECT COUNT(*) FROM Channel WHERE ProjectID=(SELECT ID FROM Project WHERE Key='other');") == 0,
            "Concurrent first deliveries post only once in the current Jira project");
        await threads.HandleWebhookAsync(new("jira:issue_created", "99999", "SWARM-999", null), default);
        Check(discord.Count("create-post") == before + 1, "An issue deleted before delivery gets no post");

        // 9. Forum tag limits: 20 tags per forum, 20-character names, at most 5 applied.
        await discord.AddForumTagsAsync(forum, Enumerable.Range(0, IssueThreadService.MaxForumTags - discord.Tags[forum].Count)
            .Select(i => $"filler-{i}").ToList(), default);
        var story = (await Call("work_item", "create", new(session, Summary: "A story", Type: "Story"))).GetProperty("item");
        var storyPost = ulong.Parse((await Call("work_item", "thread", new(session, Key: story.GetProperty("key").GetString()!)))
            .GetProperty("thread").GetProperty("threadId").GetString()!);
        Check(discord.Tags[forum].Count == 20 && discord.TagNames(storyPost).SequenceEqual(["To Do"]),
            "A full forum skips the new tag and still creates the post");
        Check(IssueThreadService.TagName("Waiting for customer review").Length == 20, "Tag names are clipped to 20 characters");

        // 10. Deleting the issue in Jira marks the embed deleted and keeps the thread.
        var deletedIssue = await client.GetIssueAsync(bugKey, default);
        jira.Delete(bugKey);
        string deletedPayload = Payload("jira:issue_deleted", deletedIssue);
        (status, delivery) = await Deliver(deletedPayload, JiraWebhookSignature.Sign("webhook-test-secret", Encoding.UTF8.GetBytes(deletedPayload)));
        Check(status == 200 && delivery is { Event: "jira:issue_deleted" }, "Delete events are accepted");
        await threads.HandleWebhookAsync(delivery!, default);
        var tombstone = discord.Embeds[linkedEmbed.Key];
        Check(tombstone.Color == IssueEmbed.DeletedColor && tombstone.Description!.Contains("deleted in Jira") &&
            tombstone.Url is null && tombstone.Title == $"{bugKey}: Fix filters" &&
            discord.Channels.ContainsKey(FakeIssueDiscord.ExistingThread), "Jira deletion marks the embed deleted and keeps the thread");
        Check(await Count($"SELECT COUNT(*) FROM IssueThread WHERE JiraIssueKey='{bugKey}' AND DeletedInJiraAt IS NOT NULL;") == 1,
            "The link records the deletion");
        // An update webhook for an issue that is already gone changes nothing.
        await threads.HandleWebhookAsync(new("jira:issue_updated", deletedIssue.GetProperty("id").GetString(), bugKey, null), default);
        Check(discord.Embeds[linkedEmbed.Key].Color == IssueEmbed.DeletedColor, "A late update keeps the deleted embed");
        // Webhooks for issues without a thread never touch Discord.
        int callsBefore = discord.Calls.Count;
        await threads.HandleWebhookAsync(new("jira:issue_updated", "99999", "SWARM-999", null), default);
        Check(discord.Calls.Count == callsBefore, "Unlinked issues are ignored");

        // 11. A project without a #jira forum and without a saved category gets a clear error.
        var betaError = await Reject("jira_forum_unavailable", () => Call("work_item", "thread", new(betaSession, Key: taskKey)));
        Check(betaError.Message.Contains("/setup-project"), "The error says to run /setup-project again");
        Check(await Count("SELECT COUNT(*) FROM pragma_foreign_key_check;") == 0, "No broken foreign keys");
    }

    private static async Task Execute(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
