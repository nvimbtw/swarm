using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using DiscordBot.Commands;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord.Rest;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

/// <summary>
/// Jira-aware prompts: @swarm and /agent inside a Jira issue's thread add the issue as context, link the
/// request to the issue and show the working agents in its embed. FakeJira and FakeIssueDiscord only.
/// </summary>
static class JiraMentionChecks
{
    const ulong Bot = 1000, Owner = 1001;
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static async Task Until(Func<bool> condition, string message)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Check(condition(), message);
    }

    public static async Task RunAsync()
    {
        ComposeLimits();

        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1",
                ["Workspace:Projects:0:JiraProjectKey"] = FakeJira.Project,
                ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
                ["Workspace:Projects:0:MemberDiscordIds:0"] = Owner.ToString()
            }).Build());

        var registry = new SessionRegistry(new SessionRepository(database));
        var defaults = new WorkerDefaults(new WorkerDefaultRepository(database), registry);
        var router = new AgentRouter(registry, new TestAgentSink(), new WorkRequestRepository(database));
        var submitted = new ConcurrentQueue<JsonElement>();
        var connection = Guid.NewGuid();
        router.Connect(connection, async (message, _) =>
        {
            var payload = JsonSerializer.SerializeToElement(message, JsonOptions).GetProperty("payload");
            submitted.Enqueue(payload.Clone());
            await router.AcceptAsync(connection, "agent.reply", JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(),
                sessionId = payload.GetProperty("sessionId").GetGuid(), status = "queued"
            }));
        }, () => true);
        var identity = new InstallationIdentity(Owner.ToString(), "machine", "Laptop");
        var alice = new SessionRegistration(Guid.NewGuid(), "Alice-codex", "alpha", "codex", "solo", true);
        var bob = alice with { SessionId = Guid.NewGuid(), Name = "Bob-claude", Harness = "claude" };
        await registry.RegisterAsync(connection, identity, alice);
        await registry.RegisterAsync(connection, identity, bob);

        var jira = new FakeJira();
        var client = jira.Client();
        var discord = new FakeIssueDiscord();
        var threads = new IssueThreadService(database, client, discord, NullLogger<IssueThreadService>.Instance);
        var workspace = new WorkspaceService(registry, new WorkspaceRepository(database), new JiraTracker(database, client, threads));
        var delivery = new AgentPromptDelivery(router,
            new IssuePromptContext(threads, client, NullLogger<IssuePromptContext>.Instance));
        var mentionDiscord = new MentionDiscord();
        var mentions = new SwarmMentionService(registry, defaults, delivery, mentionDiscord);

        async Task<JsonElement> Call(string entity, string action, WorkspaceRequest request) =>
            JsonSerializer.SerializeToElement(await workspace.ExecuteAsync(connection, $"workspace.{entity}.{action}", request, default), JsonOptions);
        Task<long> Count(string sql) => Scalar(database, sql);
        IssueEmbed EmbedOf(ulong thread) => discord.Embeds.Single(e => e.Key.Channel == thread).Value;
        IssueEmbedField? AgentField(ulong thread) => EmbedOf(thread).Fields.SingleOrDefault(f =>
            f.Name.StartsWith(IssueThreadService.AgentWorkingField) || f.Name.StartsWith(IssueThreadService.AgentsWorkingField) ||
            f.Name == IssueThreadService.LastAgentField);
        ulong nextMessage = 50_000;
        async Task<JsonElement> Mention(ulong channel, string text, MentionMessage? replyTo = null)
        {
            submitted.Clear();
            var message = new MentionMessage(++nextMessage, channel, 1, Owner, "Owner", false, false, $"<@{Bot}> {text}",
                new HashSet<ulong> { Bot }, [], [], replyTo?.Id, replyTo);
            Check(await mentions.HandleAsync(message, Bot) == MentionOutcome.Sent, "The mention is sent");
            Check(submitted.TryDequeue(out var payload), "The prompt reached the agent");
            return payload;
        }
        async Task<(JsonElement Payload, string Receipt)> Agent(ulong channel, SessionRegistration session, string prompt)
        {
            submitted.Clear();
            string receipt = "";
            var selected = registry.List(Owner.ToString()).Single(s => s.SessionId == session.SessionId);
            await delivery.DeliverAsync(new((_, embed) => { receipt = embed.Description ?? ""; return Task.FromResult(1UL); },
                _ => Task.CompletedTask), Owner.ToString(), channel, selected, prompt);
            Check(submitted.TryDequeue(out var payload), "The /agent prompt reached the agent");
            return (payload, receipt);
        }
        Task Finish(JsonElement payload, string status = "completed") =>
            router.AcceptAsync(connection, "agent.event", JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(),
                sessionId = payload.GetProperty("sessionId").GetGuid(), status, output = "done"
            }));
        static string Prompt(JsonElement payload) => payload.GetProperty("prompt").GetString()!;
        static string Request(JsonElement payload) => payload.GetProperty("requestId").GetGuid().ToString();

        // An issue with a #jira forum post, an Epic with one, and a plain channel.
        var task = (await Call("work_item", "create", new(alice.SessionId, Summary: "Search features", Type: "Bug", DescriptionMarkdown: "Reproduce the bug"))).GetProperty("item");
        string taskKey = task.GetProperty("key").GetString()!;
        ulong post = ulong.Parse((await Call("work_item", "thread", new(alice.SessionId, Key: taskKey)))
            .GetProperty("thread").GetProperty("threadId").GetString()!);
        string epicKey = (await Call("initiative", "create", new(alice.SessionId, Summary: "Agent collaboration")))
            .GetProperty("item").GetProperty("key").GetString()!;
        ulong epicPost = ulong.Parse((await Call("initiative", "thread", new(alice.SessionId, Key: epicKey)))
            .GetProperty("thread").GetProperty("threadId").GetString()!);
        long postRow = await Count($"SELECT ID FROM Thread WHERE DiscordThreadID='{post}';");
        await defaults.SetAsync(Owner.ToString(), post, WorkerScope.Everywhere, alice.SessionId);

        // 1. Outside an issue thread nothing changes.
        var plain = await Mention(FakeIssueDiscord.General, "hello");
        Check(Prompt(plain) == "hello", "A prompt outside an issue thread gets no context");
        Check(await Count($"SELECT COUNT(*) FROM WorkRequest WHERE ID='{Request(plain)}' AND ThreadID IS NULL;") == 1,
            "A request from a plain channel is not linked to any issue");
        int editsBefore = discord.Count("edit");
        await Finish(plain);
        await Task.Delay(100);
        Check(discord.Count("edit") == editsBefore, "Requests outside issue threads never touch issue embeds");

        // 2. @swarm in the issue's post: context, link, embed field.
        var first = await Mention(post, "please fix the ranking");
        string expectedLine = $"Jira issue {taskKey}: Search features (To Do, Bug) <{FakeJira.BaseUrl}/browse/{taskKey}>";
        Check(Prompt(first).StartsWith(expectedLine + "\n") && Prompt(first).Contains("work_item_get / work_item_update") &&
            Prompt(first).EndsWith(PromptContext.Separator + "please fix the ranking"),
            "@swarm in an issue thread prepends the issue key, summary, status, type, link and tool hint");
        Check(mentionDiscord.Replies.Last().Embed?.Description?.Contains($"Jira issue {taskKey} as context") == true &&
            !mentionDiscord.Replies.Last().Embed!.Description!.Contains("work_item_get"),
            "The receipt shows the person's text and a short context note, not the context itself");
        Check(await Count($"SELECT COUNT(*) FROM WorkRequest WHERE ID='{Request(first)}' AND ThreadID={postRow};") == 1,
            "The request is linked to the issue's thread in WorkRequest.ThreadID");
        Check(EmbedOf(post).Description == "Reproduce the bug", "Agent activity preserves the issue description");
        var field = AgentField(post);
        Check(field is { Name: IssueThreadService.AgentWorkingField } && field.Value.Contains("**Alice-codex**") &&
            field.Value.Contains($"<@{Owner}>") && field.Value.Contains("since <t:") && !field.Inline,
            "The issue embed shows the working agent, its owner and since when");
        Check(discord.Embeds.Count(e => e.Key.Channel == post) == 1, "The field is added by editing the embed in place");

        // 3. A second agent through /agent: both are listed.
        var (second, receipt) = await Agent(post, bob, "write the tests");
        Check(Prompt(second).StartsWith(expectedLine) && Prompt(second).EndsWith("write the tests") &&
            receipt.StartsWith("write the tests") && receipt.Contains("as context"), "/agent gets the same context");
        field = AgentField(post);
        Check(field!.Name == $"{IssueThreadService.AgentsWorkingField} (2)" && field.Value.Contains("Alice-codex") &&
            field.Value.Contains("Bob-claude") && field.Value.IndexOf("Alice") < field.Value.IndexOf("Bob"),
            "Two agents at once are both listed, oldest first");
        // A second prompt to the same agent is one line.
        var third = await Mention(post, "and the docs");
        Check(AgentField(post)!.Value.Contains("· 2 requests") && AgentField(post)!.Name.EndsWith("(2)"),
            "Several requests to one agent show as one agent");

        // 4. Re-renders from a webhook or a tool write keep the field.
        await client.EditIssueAsync(taskKey, new() { ["summary"] = "Search with filters" }, null, default);
        await threads.HandleWebhookAsync(new("jira:issue_updated", null, taskKey, null), default);
        Check(EmbedOf(post).Title.EndsWith("Search with filters") && AgentField(post)!.Name.EndsWith("(2)"),
            "A Jira webhook re-render keeps the agent field");
        await Call("work_item", "update", new(alice.SessionId, Key: taskKey, Status: "In Progress"));
        Check(EmbedOf(post).Fields.Single(f => f.Name == "Status").Value == "In Progress" && AgentField(post)!.Name.EndsWith("(2)"),
            "A tool write re-render keeps the agent field");

        // 5. Finishing updates the field; Jira is not needed for that.
        jira.Override = _ => FakeJira.Plain(HttpStatusCode.ServiceUnavailable, "down");
        int jiraCalls = jira.Requests.Count;
        await Finish(first);
        await Finish(third);
        await Until(() => AgentField(post) is { Name: IssueThreadService.AgentWorkingField } f && f.Value.Contains("Bob-claude") &&
            !f.Value.Contains("Alice"), "When one agent finishes, only the other is listed");
        Check(jira.Requests.Count == jiraCalls, "Request updates re-render from the last shown issue without calling Jira");
        await Finish(second, "failed");
        await Until(() => AgentField(post) is { Name: IssueThreadService.LastAgentField } f && f.Value.Contains("Bob-claude") &&
            f.Value.Contains("failed"), "When the last agent finishes the field becomes 'Last agent … failed'");
        Check(EmbedOf(post).Title.EndsWith("Search with filters") && discord.Embeds.Count(e => e.Key.Channel == post) == 1,
            "The rest of the embed is unchanged and still edited in place");

        // 6. Jira down: the stored key and title are used and the prompt is still sent.
        var fallback = await Mention(post, "status?");
        Check(Prompt(fallback).StartsWith($"Jira issue {taskKey}: Search with filters (Jira did not answer") &&
            Prompt(fallback).EndsWith("status?"), "When Jira fails the stored issue title is used and the prompt still goes");
        Check(await Count($"SELECT COUNT(*) FROM WorkRequest WHERE ID='{Request(fallback)}' AND ThreadID={postRow};") == 1 &&
            AgentField(post)!.Name == IssueThreadService.AgentWorkingField, "The fallback request is linked and shown");
        jira.Override = null;
        Check(!jira.Requests.Any(r => r.Method != "GET" && r.Path.Contains("comment")), "The feature never writes comments to Jira");

        // 7. Epics point at the initiative tools.
        var epicPrompt = await Mention(epicPost, "plan it");
        Check(Prompt(epicPrompt).Contains("initiative_get / initiative_update") && !Prompt(epicPrompt).Contains("work_item_get"),
            "An Epic's thread suggests the initiative tools");

        // 8. A long reply quote gives way to the issue context; the person's text is never cut.
        var longQuote = new MentionMessage(++nextMessage, post, 1, 7, "Ana", false, false, new string('q', 5000),
            new HashSet<ulong>(), [], []);
        var quoted = await Mention(post, "what about this?", longQuote);
        Check(Prompt(quoted).Length <= PromptContext.MaxPrompt && Prompt(quoted).StartsWith($"Jira issue {taskKey}: Search with filters (In Progress, Bug) <") &&
            Prompt(quoted).Contains(PromptContext.Separator + "what about this?\n\n---\nContext: this is a reply") &&
            Prompt(quoted).Contains("work_item_get"), "The quoted message shrinks so the full issue context fits");
        string longOwn = new('o', 3990);
        var crowded = await Mention(post, longOwn);
        Check(Prompt(crowded) == longOwn, "A prompt that leaves no room is sent whole without context");

        // 9. A /track-linked thread works the same way.
        string bugKey = jira.SeedIssue("Fix filters");
        await threads.TrackAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.ExistingThread, Owner, bugKey, default);
        var tracked = await Mention(FakeIssueDiscord.ExistingThread, "look");
        Check(Prompt(tracked).StartsWith($"Jira issue {bugKey}: Fix filters (To Do, Task)") &&
            AgentField(FakeIssueDiscord.ExistingThread)?.Value.Contains("Alice-codex") == true,
            "A thread linked with /track gets the context and the agent field");

        // 10. Restart: unfinished linked requests are marked unknown and their embeds updated.
        var restarted = new IssueThreadService(database, client, discord, NullLogger<IssueThreadService>.Instance);
        long unfinished = await Count("SELECT COUNT(*) FROM WorkRequest WHERE ThreadID IS NOT NULL AND FinishedAt IS NULL;");
        Check(unfinished >= 3, "Some linked requests are still running before the restart");
        await restarted.RecoverAfterRestartAsync(default);
        Check(await Count("SELECT COUNT(*) FROM WorkRequest WHERE ThreadID IS NOT NULL AND FinishedAt IS NULL;") == 0 &&
            await Count("SELECT COUNT(*) FROM WorkRequest WHERE Status='unknown' AND Error LIKE 'Swarm restarted%';") == unfinished,
            "A restart marks interrupted linked requests unknown");
        await Until(() => AgentField(post) is { Name: IssueThreadService.LastAgentField } f && f.Value.Contains("result unknown") &&
            AgentField(FakeIssueDiscord.ExistingThread)?.Name == IssueThreadService.LastAgentField &&
            AgentField(epicPost)?.Name == IssueThreadService.LastAgentField,
            "After a restart the embeds stop showing agents as working");
        await restarted.RecoverAfterRestartAsync(default);
        Check(await Count("SELECT COUNT(*) FROM RequestEvent WHERE Error LIKE 'Swarm restarted%';") == unfinished,
            "Recovery is idempotent");

        Console.WriteLine("Jira-aware @swarm and /agent checks passed.");
    }

    /// <summary>Context shrinks first; the person's prompt is never cut.</summary>
    static void ComposeLimits()
    {
        var link = new IssueThreadLink(1, "SWARM-7", "SWARM", 1, "SWARM-7: " + new string('s', 95), false);
        var blocks = IssuePromptContext.Blocks(link, null, false, false, "https://x/browse/SWARM-7");
        var context = new PromptContext(blocks);
        Check(blocks.Count == 4 && blocks[0].Contains("Jira did not answer") && blocks[0].Contains("initiative_get") &&
            blocks[^1] == "Jira issue SWARM-7", "Fallback blocks shrink to the key alone");
        Check(blocks.Zip(blocks.Skip(1)).All(pair => pair.First.Length > pair.Second.Length), "Blocks are richest first");
        foreach (int size in new[] { 0, 1, 3500, 3700, 3800, 3900, 3970, 3980, 3995, 4000 })
        {
            string own = new('o', Math.Max(size, 1));
            var (prompt, with) = PromptContext.Compose(context, own);
            Check(prompt.Length <= PromptContext.MaxPrompt && prompt.EndsWith(own) && (with == prompt.StartsWith("Jira issue")),
                $"A {size}-character prompt stays whole and within the limit");
            Check(with == (own.Length + PromptContext.Separator.Length + blocks[^1].Length <= PromptContext.MaxPrompt),
                $"Context is left out only when even the key does not fit ({size})");
        }
        Check(PromptContext.Compose(context, new string('o', 100)).Prompt.StartsWith(blocks[0] + PromptContext.Separator) &&
            PromptContext.Compose(context, new string('o', 4000 - blocks[1].Length - 5)).Prompt.StartsWith(blocks[1] + PromptContext.Separator),
            "The richest block that fits is used");
        Check(PromptContext.Compose(null, "x") == ("x", false), "No provider, no change");
        var longSummary = IssuePromptContext.Blocks(link with { Title = "SWARM-7: " + new string('l', 600) }, null, false, false, null);
        Check(longSummary[0].Length < 600, "Long summaries are clipped");
    }

    static async Task<long> Scalar(Swarm.Server.Db.DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    sealed class MentionDiscord : IMentionDiscord
    {
        public sealed record Reply(string Content, EmbedProperties? Embed);
        public ConcurrentQueue<Reply> Replies { get; } = new();
        private ulong next = 90_000;
        public Task<MentionMessage?> GetMessageAsync(ulong channelId, ulong messageId, CancellationToken ct) =>
            Task.FromResult<MentionMessage?>(null);
        public Task<ulong> ReplyAsync(ulong channelId, ulong replyTo, string content, EmbedProperties? embed, CancellationToken ct)
        {
            Replies.Enqueue(new(content, embed));
            return Task.FromResult(Interlocked.Increment(ref next));
        }
        public Task EditAsync(ulong channelId, ulong messageId, string content, CancellationToken ct) => Task.CompletedTask;
    }
}
