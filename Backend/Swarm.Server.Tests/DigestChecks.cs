using Microsoft.Extensions.Logging.Abstractions;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Digest;
using Swarm.Server.Issues;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

/// <summary>The daily digest and /digest against FakeIssueDiscord, FakeDigestDiscord and FakeJira only.</summary>
static class DigestChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static readonly TimeZoneInfo Ljubljana = TimeZoneInfo.FindSystemTimeZoneById("Europe/Ljubljana");
    static readonly DateOnly Day = new(2026, 12, 12);

    public static async Task RunAsync()
    {
        Scheduling();
        Options();
        await DailyPostAsync();
        Limits();
        Console.WriteLine("Daily digest, Jira touch recording and /digest checks passed.");
    }

    private static void Scheduling()
    {
        var schedule = new DigestSchedule(new TimeOnly(18, 0), Ljubljana);
        // Winter: CET is UTC+1. Summer: CEST is UTC+2.
        Check(schedule.DueAt(Day) == new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero), "18:00 CET is 17:00 UTC");
        Check(schedule.DueAt(new(2026, 7, 1)) == new DateTimeOffset(2026, 7, 1, 16, 0, 0, TimeSpan.Zero), "18:00 CEST is 16:00 UTC");
        var before = new DateTimeOffset(2026, 12, 12, 16, 59, 0, TimeSpan.Zero);
        var after = new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero);
        Check(schedule.LatestDue(before) == Day.AddDays(-1) && schedule.LatestDue(after) == Day,
            "A day's digest is due at its local digest time, not before");
        Check(schedule.NextDue(before) == after && schedule.NextDue(after) == after.AddDays(1), "Next digest time");
        // 23:30 UTC on the 11th is already the 12th in Ljubljana.
        Check(schedule.LocalDate(new DateTimeOffset(2026, 12, 11, 23, 30, 0, TimeSpan.Zero)) == Day, "Local date uses the time zone");
        var (from, to) = schedule.Window(Day);
        Check(from == after.AddDays(-1) && to == after, "A digest covers the 24 hours up to its time");
        // Spring forward on 29 March 2026: 02:30 doesn't exist, so it runs at 03:30 CEST (01:30 UTC); that window is 23h.
        var night = new DigestSchedule(new TimeOnly(2, 30), Ljubljana);
        Check(night.DueAt(new(2026, 3, 29)) == new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero), "A skipped local time moves an hour later");
        var spring = schedule.Window(new(2026, 3, 29));
        Check(spring.To - spring.From == TimeSpan.FromHours(23), "Windows follow daylight-saving changes without gaps");
        var utc = new DigestSchedule(new TimeOnly(9, 15), TimeZoneInfo.Utc);
        Check(utc.DueAt(Day) == new DateTimeOffset(2026, 12, 12, 9, 15, 0, TimeSpan.Zero), "Other zones and times");

        Check(DigestWorker.SleepFor(before, after, true) == TimeSpan.FromMinutes(1), "The worker sleeps until the digest time");
        Check(DigestWorker.SleepFor(after, after.AddDays(1), true) == DigestWorker.MaxSleep, "…but wakes at least hourly");
        Check(DigestWorker.SleepFor(after, after.AddDays(1), false) == DigestWorker.RetryDelay, "…and retries failures sooner");
    }

    private static void Options()
    {
        DigestOptions Parse(params (string Key, string Value)[] values) => DigestOptions.From(
            new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build());
        bool Throws(params (string, string)[] values)
        {
            try { Parse(values); return false; }
            catch (InvalidOperationException) { return true; }
        }

        var defaults = Parse();
        Check(defaults.Enabled && defaults.Time == new TimeOnly(18, 0) && defaults.TimeZone.Id == "Europe/Ljubljana",
            "Defaults: enabled, 18:00, Europe/Ljubljana");
        var custom = Parse(("SWARM_DIGEST_ENABLED", "false"), ("SWARM_DIGEST_TIME", "7:30"),
            ("SWARM_DIGEST_TIMEZONE", "America/New_York"), ("Swarm:Digest:Time", "20:00"));
        Check(!custom.Enabled && custom.Time == new TimeOnly(7, 30) && custom.TimeZone.Id == "America/New_York",
            "Environment values win over appsettings");
        Check(Parse(("Swarm:Digest:Time", "20:00")).Time == new TimeOnly(20, 0), "appsettings are the fallback");
        Check(Throws(("SWARM_DIGEST_TIME", "6pm")) && Throws(("SWARM_DIGEST_TIME", "25:00")) &&
            Throws(("SWARM_DIGEST_TIMEZONE", "Mars/Olympus")) && Throws(("SWARM_DIGEST_ENABLED", "maybe")),
            "Invalid digest settings are configuration errors");
    }

    private static async Task DailyPostAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:Name"] = "Alpha",
            ["Workspace:Projects:0:GuildId"] = FakeIssueDiscord.Guild.ToString(),
            ["Workspace:Projects:0:JiraProjectKey"] = FakeJira.Project,
            ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
            ["Workspace:Projects:0:MemberDiscordIds:0"] = "1001",
            ["Workspace:Projects:0:MemberDiscordIds:1"] = "1002",
            // Another server with its own project (whose category no longer exists) and an outsider.
            ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "2",
            ["Workspace:Projects:1:DiscordCategoryId"] = "900",
            ["Workspace:Projects:1:MemberDiscordIds:0"] = "1001",
            ["Workspace:Projects:1:MemberDiscordIds:1"] = "2001"
        }).Build());

        var registry = new SessionRegistry(new SessionRepository(database));
        var connection = Guid.NewGuid();
        var builder = Guid.NewGuid();
        var reviewer = Guid.NewGuid();
        var elsewhere = Guid.NewGuid();
        await registry.RegisterAsync(connection, new("1001", "machine", "Laptop"), new(builder, "builder", "alpha", "codex", "swarm"));
        await registry.RegisterAsync(connection, new("1002", "machine-2", "Desktop"), new(reviewer, "reviewer", "alpha", "claude-code", "swarm"));
        await registry.RegisterAsync(connection, new("1001", "machine", "Laptop"), new(elsewhere, "beta-agent", "beta", "codex", "swarm"));

        // Requests: persisted the way AgentRouter does, then dated inside the 12 December window.
        var requests = new WorkRequestRepository(database);
        var inWindow = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        async Task<Guid> Request(Guid target, string prompt, string status, DateTimeOffset at, ulong channel = 0,
            AgentRequester? from = null, string? model = null)
        {
            var id = Guid.NewGuid();
            await requests.CreateWorkRequestAsync(id, from is null ? "1002" : "1001",
                new(target, prompt, Model: model, Requester: from), default, channel);
            if (status != "sending") await requests.RecordRequestUpdateAsync(id, status);
            await Sql(database, "UPDATE WorkRequest SET CreatedAt=$at WHERE ID=$id;",
                ("$at", at.ToString("O")), ("$id", id.ToString()));
            return id;
        }
        await Request(builder, "Fix the **login** bug <@1002>\nDetails on the next line", "completed", inWindow, 777, model: "gpt-5.5");
        await Request(builder, "Add tests for the digest", "failed", inWindow.AddMinutes(5));
        await Request(builder, new string('x', 300), "queued", inWindow.AddMinutes(10));
        await Request(builder, "Fourth prompt", "completed", inWindow.AddMinutes(15));
        var handoff = new AgentRequester(builder, "builder", null);
        await Request(reviewer, "Review the login fix", "completed", inWindow.AddMinutes(20), 777, handoff);
        await Request(reviewer, "Review the tests", "started", inWindow.AddMinutes(25), 0, handoff);
        await Request(elsewhere, "Handoff into another project", "completed", inWindow.AddMinutes(30), 0, handoff);
        // Outside the window (before the previous digest time, and after this one), and a result notification.
        await Request(builder, "Too early", "completed", new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero));
        await Request(builder, "Too late", "completed", new DateTimeOffset(2026, 12, 12, 17, 0, 0, TimeSpan.Zero));
        await Request(builder, "[Swarm agent result] ...", "completed", inWindow,
            from: new AgentRequester(reviewer, "reviewer", null, "result"));
        Check(await Scalar(database, "SELECT COUNT(*) FROM WorkRequest WHERE DiscordChannelID='777';") == 2,
            "Requests remember the Discord channel they came from");

        // Jira touches are recorded by the MCP issue tools, on behalf of the calling session.
        var fakeJira = new FakeJira();
        var tools = new WorkspaceService(registry, new WorkspaceRepository(database), new JiraTracker(database, fakeJira.Client()));
        await tools.ExecuteAsync(connection, "workspace.work_item.create", new(reviewer, Summary: "Login fails on Safari"), default);
        await tools.ExecuteAsync(connection, "workspace.work_item.update", new(reviewer, Key: "SWARM-1", Summary: "Login fails on Safari 18"), default);
        await tools.ExecuteAsync(connection, "workspace.work_item.update", new(builder, Key: "SWARM-1", Labels: ["web"]), default);
        await tools.ExecuteAsync(connection, "workspace.work_item.get", new(builder, Key: "SWARM-1"), default);
        await tools.ExecuteAsync(connection, "workspace.work_item.list", new(builder), default);
        Check(await Scalar(database, "SELECT COUNT(*) FROM IssueTouch;") == 3 &&
            await Scalar(database, $"SELECT COUNT(*) FROM IssueTouch WHERE SessionID='{reviewer}' AND Action='create' AND JiraIssueKey='SWARM-1';") == 1 &&
            await Scalar(database, $"SELECT COUNT(*) FROM IssueTouch WHERE SessionID='{builder}' AND Action='update';") == 1,
            "Creates and updates are recorded per session; reads are not");
        await Sql(database, "UPDATE IssueTouch SET CreatedAt=$at;", ("$at", inWindow.AddHours(1).ToString("O")));

        var clock = new TestClock { Now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero) };
        var discord = new FakeIssueDiscord();
        var poster = new FakeDigestDiscord();
        var options = new DigestOptions(true, new TimeOnly(18, 0), Ljubljana);
        DigestService Service() => new(new DigestRepository(database), options,
            new ProjectAgentChannel(database, discord, NullLogger<ProjectAgentChannel>.Instance), poster, discord, clock,
            NullLogger<DigestService>.Instance);
        var digests = Service();

        // Before 18:00 the latest due day is the 11th, which had no activity: nothing is posted, nothing created.
        Check(await digests.PostDueAsync(default) && poster.Posts.Count == 0 && discord.Count("create-text") == 0,
            "Nothing is posted before the digest time or for an empty day");

        var report = await digests.BuildAsync((await new DigestRepository(database).ProjectAsync(1, default))!, Day, default);
        Check(report.Sections.Select(s => s.Agent.Name).SequenceEqual(["builder", "reviewer"]),
            "One section per agent of the project, in order of first activity");
        var builderSection = report.Sections[0];
        var reviewerSection = report.Sections[1];
        Check(builderSection.Received.Count == 4 && builderSection.Handoffs.Count == 3 && builderSection.Touches.Count == 1,
            "Builder: four requests from people (no results, nothing outside the window), three handoffs, one Jira update");
        Check(reviewerSection.Received.Count == 2 && reviewerSection.Received.All(r => r.FromAgent) &&
            reviewerSection.Touches.Count == 2, "Reviewer: two requests from an agent, one issue created and updated");

        clock.Now = new DateTimeOffset(2026, 12, 12, 17, 5, 0, TimeSpan.Zero);
        Check(await digests.PostDueAsync(default), "The due digest posts");
        // beta's agent received a cross-project handoff, but beta's category is gone: no channel, no post, no retry.
        Check(poster.Posts.Count == 1 && discord.Count("create-text") == 2, "One message for the one reachable active project");
        var (channel, embeds) = poster.Posts[0];
        Check(discord.Channels[channel] is { Name: "agents", ParentId: FakeIssueDiscord.Category },
            "The digest goes to the project's #agents channel");
        Check(embeds.Count == 1, "A small day fits one embed");
        string text = embeds[0].Description!;
        Check(embeds[0].Title.Contains("Alpha") && embeds[0].Title.Contains("12 Dec 2026"), "Titled with project and day");
        Check(text.StartsWith("2 agents · 6 requests · 3 handoffs · 1 Jira issue"), "Summary line counts the day");
        Check(text.Contains("**builder** · <@1001> · codex · gpt-5.5") && text.Contains("**reviewer** · <@1002> · claude-code"),
            "Sections name the agent, owner, harness and model");
        Check(text.Contains("📥 4 requests (4 from people) · ✅ 2 ❌ 1 ⏳ 1"), "Counts by outcome");
        Check(text.Contains("📥 2 requests (2 from agents) · ✅ 1 ⏳ 1"), "Requests from agents are counted apart");
        Check(text.Contains("Fix the \\*\\*login\\*\\* bug \\<\\@1002\\>”") && !text.Contains("Details on the next line"),
            "Excerpts use the first line, with Markdown and mentions neutralized");
        Check(text.Contains($"[open](https://discord.com/channels/{FakeIssueDiscord.Guild}/777)"), "Excerpts link to their Discord channel");
        Check(text.Contains("“" + new string('x', DigestRenderer.ExcerptLength - 1) + "…”"), "Long prompts are truncated");
        Check(text.Contains("• …and 1 more") && !text.Contains("Fourth prompt"), "At most three excerpts per agent");
        Check(text.Contains("🤖 builder: “Review the login fix”"), "Agent requests name the sending agent");
        Check(text.Contains("↪ **builder** → **reviewer** ×2 · ✅ 1 ⏳ 1") && text.Contains("↪ **builder** → **beta-agent** · ✅ 1"),
            "Handoffs are listed as A → B, also across projects");
        Check(text.Contains("🎫 [SWARM-1](https://fake-site.atlassian.net/browse/SWARM-1) Login fails on Safari 18 — created, updated ×1") &&
            text.Contains("Login fails on Safari 18 — updated"), "Jira issues touched, with links and what happened");
        Check(!text.Contains("Too early") && !text.Contains("Too late") && !text.Contains("Swarm agent result"),
            "Only the window's requests, without result notifications");
        Check(embeds[0].Footer.Contains("Fri 11 Dec 18:00 → Sat 12 Dec 18:00 (Europe/Ljubljana)"), "Footer shows the local window");

        Check(await digests.PostDueAsync(default) && poster.Posts.Count == 1, "The same day is never posted twice");
        Check(await Service().PostDueAsync(default) && poster.Posts.Count == 1, "…not even after a restart");
        Check(await Scalar(database, "SELECT COUNT(*) FROM ProjectDigest WHERE LastDigestDate='2026-12-12' AND DiscordMessageID IS NOT NULL;") == 1,
            "The posted day and message are recorded");
        Check(discord.Channels.Values.Count(c => c.Name == "agents") == 1, "Only reachable projects get an #agents channel");

        // A failed post releases the day, so it is retried; the next day's digest posts once.
        await Request(builder, "Next day work", "completed", new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero));
        clock.Now = new DateTimeOffset(2026, 12, 13, 17, 1, 0, TimeSpan.Zero);
        poster.Fail = true;
        Check(!await digests.PostDueAsync(default) && poster.Posts.Count == 1, "A Discord failure reports a retry");
        Check(await Scalar(database, "SELECT COUNT(*) FROM ProjectDigest WHERE LastDigestDate='2026-12-12';") == 1,
            "A failed post releases its day");
        poster.Fail = false;
        Check(await digests.PostDueAsync(default) && poster.Posts.Count == 2 &&
            poster.Posts[1].Embeds[0].Description!.Contains("Next day work") &&
            !poster.Posts[1].Embeds[0].Description!.Contains("Fix the"), "The retry posts the next day's digest once");

        // /digest: the channel's project, members only.
        var reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.General, 1001, "2026-12-12", default);
        Check(reply.Message is null && reply.Parts.Single().Single().Description == text, "/digest shows the posted digest");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.ExistingThread, 1002, "yesterday", default);
        Check(reply.Parts.Count == 1, "/digest works in threads and accepts 'yesterday'");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, channel, 1001, null, default);
        Check(reply.Parts.Count == 1 && reply.Parts[0][0].Description!.Contains("Next day work"), "/digest defaults to today");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.General, 2001, null, default);
        Check(reply.Parts.Count == 0 && reply.Message!.Contains("not an active member"), "/digest refuses non-members");
        reply = await digests.ForChannelAsync(2, FakeIssueDiscord.General, 1001, null, default);
        Check(reply.Parts.Count == 0 && reply.Message!.Contains("can't see"), "/digest refuses channels of another server");
        var stray = discord.AddThread(4242, "elsewhere");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, stray, 1001, null, default);
        Check(reply.Parts.Count == 0 && reply.Message!.Contains("isn't part of a Swarm project"), "/digest outside a project");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.General, 1001, "2026-12-20", default);
        Check(reply.Message == "That day hasn't happened yet.", "/digest refuses future days");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.General, 1001, "12/12/2026", default);
        Check(reply.Message!.StartsWith("Use a date"), "/digest validates the date");
        reply = await digests.ForChannelAsync(FakeIssueDiscord.Guild, FakeIssueDiscord.General, 1001, "2026-12-01", default);
        Check(reply.Parts.Count == 0 && reply.Message!.StartsWith("No agent activity"), "/digest says when a day was quiet");
    }

    private static void Limits()
    {
        var project = new DigestProject(1, "alpha", new string('P', 300), 1, "1");
        var agents = new Dictionary<Guid, DigestAgent>();
        var sections = new List<DigestSection>();
        for (int i = 0; i < 40; i++)
        {
            var agent = new DigestAgent(Guid.NewGuid(), $"agent-{i}-" + new string('n', 200), "codex", "1001", null);
            agents[agent.SessionId] = agent;
            var received = Enumerable.Range(0, 6).Select(j => new DigestRequest(Guid.NewGuid(), agent.SessionId, null,
                "agent.submit", "completed", new string('p', 500), new string('m', 200), "123", "")).ToList();
            var touches = Enumerable.Range(0, 9).Select(j => new DigestTouch(agent.SessionId, $"SWARM-{i * 10 + j}",
                new string('s', 255), "https://fake-site.atlassian.net/browse/SWARM-" + (i * 10 + j), "create", "")).ToList();
            sections.Add(new DigestSection(agent, received, received.Take(0).ToList(), touches));
        }
        var report = new DigestReport(project, Day, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1),
            sections, agents);
        var messages = DigestRenderer.Render(report, TimeZoneInfo.Utc);
        var all = messages.SelectMany(m => m).ToList();
        Check(messages.Count <= DigestRenderer.MaxMessages, "A busy day is capped at three messages");
        Check(messages.All(m => m.Count <= DigestRenderer.MaxEmbedsPerMessage && m.Sum(DigestRenderer.Size) <= DigestRenderer.MaxMessageCharacters),
            "Each message stays within 10 embeds and 6000 characters");
        Check(all.All(e => e.Title.Length <= 256 && e.Description!.Length <= DigestRenderer.MaxDescription &&
            e.Fields.Count <= 25 && e.Footer.Length <= 2048), "Each embed stays within Discord's limits");
        Check(all[^1].Description!.Contains("more agents not shown."), "Agents past the limit are summarized");
        Check(all[0].Description!.Contains("🎫 …and 3 more issues") && all[0].Description!.Contains("• …and 3 more"),
            "Per-agent lists are capped");
        Check(DigestRenderer.Render(report with { Sections = [] }, TimeZoneInfo.Utc).Count == 0, "Empty reports render nothing");
    }

    private static async Task Sql(DatabaseService database, string sql, params (string, object?)[] parameters)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

/// <summary>Records digest posts instead of sending them. Set <see cref="Fail"/> to simulate a Discord outage.</summary>
sealed class FakeDigestDiscord : IDigestDiscord
{
    private ulong nextId = 90_000;
    public List<(ulong Channel, IReadOnlyList<IssueEmbed> Embeds)> Posts { get; } = new();
    public bool Fail { get; set; }

    public Task<ulong> PostAsync(ulong channelId, IReadOnlyList<IssueEmbed> embeds, CancellationToken ct)
    {
        if (Fail) throw new HttpRequestException("Discord is down (fake).");
        Posts.Add((channelId, embeds));
        return Task.FromResult(nextId++);
    }
}
