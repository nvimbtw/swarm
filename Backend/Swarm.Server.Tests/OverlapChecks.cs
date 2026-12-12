using System.Collections.Concurrent;
using System.Text.Json;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

/// <summary>Overlap warnings: who is compared, dedupe and re-warn, and cleanup, against a recording publisher.</summary>
static class OverlapChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "10",
                ["Workspace:Projects:0:MemberDiscordIds:0"] = "111",
                ["Workspace:Projects:0:MemberDiscordIds:1"] = "222",
                ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "20",
                ["Workspace:Projects:1:MemberDiscordIds:0"] = "111",
                ["Workspace:Projects:1:MemberDiscordIds:1"] = "222",
                ["Workspace:Projects:1:MemberDiscordIds:2"] = "333"
            }).Build());

        var registry = new SessionRegistry(new SessionRepository(database));
        var publisher = new RecordingOverlapPublisher();
        var tracker = new OverlapTracker(registry, new SessionRepository(database), publisher);
        var alice = new InstallationIdentity("111", "alice-laptop", "Alice laptop");
        var bob = new InstallationIdentity("222", "bob-desktop", "Bob desktop");
        var outsider = new InstallationIdentity("333", "carol-laptop", "Carol laptop");
        Guid aliceConnection = Guid.NewGuid(), bobConnection = Guid.NewGuid(), outsiderConnection = Guid.NewGuid();

        async Task<Guid> Register(Guid connection, InstallationIdentity owner, string name, string project = "alpha",
            string mode = "swarm", Guid? id = null)
        {
            var registration = new SessionRegistration(id ?? Guid.NewGuid(), name, project, "codex", mode, Control: true);
            await registry.RegisterAsync(connection, owner, registration);
            return registration.SessionId;
        }
        const string repo = "github.com/team/app";
        Task<IReadOnlyList<SessionOverlap>?> Report(Guid connection, Guid session, string? branch, params string[] files) =>
            tracker.ReportAsync(connection, new ActivityReport(session, repo, branch, files));

        var aliceAgent = await Register(aliceConnection, alice, "alice-codex");
        var bobAgent = await Register(bobConnection, bob, "bob-codex");

        Check(await tracker.ReportAsync(bobConnection, new ActivityReport(aliceAgent, repo, "main", ["a.cs"])) is null,
            "Another connection cannot report for a session");

        // Solo sessions are not compared, even if a connector reports them.
        var aliceSolo = await Register(aliceConnection, alice, "alice-solo", mode: "solo");
        Check((await Report(aliceConnection, aliceSolo, "main", "src/app.cs"))!.Count == 0, "Solo report is accepted but ignored");
        Check((await Report(bobConnection, bobAgent, "feat/login", "src/app.cs", "src/login.cs"))!.Count == 0,
            "A Solo session's files never overlap");
        Check(publisher.Warnings.IsEmpty, "No warning involves a Solo session");

        // A teammate's Swarm session in the same project and repository: one warning, both sides see it.
        var first = await Report(aliceConnection, aliceAgent, "main", "src/app.cs", "README.md");
        Check(first!.Count == 1 && first[0] is { Name: "bob-codex", OwnerId: "222", Branch: "feat/login",
            OwnBranch: "main", FileCount: 1 } && first[0].Files.SequenceEqual(["src/app.cs"]),
            "The reporter sees the teammate, both branches and the shared file");
        Check(publisher.Warnings.Count == 1 && publisher.Warnings.Single() is { ProjectKey: "alpha", Repo: repo } warning &&
            warning.Files.SequenceEqual(["src/app.cs"]) && warning.NewFiles.SequenceEqual(["src/app.cs"]) &&
            new[] { warning.First.Name, warning.Second.Name }.Order().SequenceEqual(["alice-codex", "bob-codex"]),
            "One #agents warning names both agents and the file");
        Check(publisher.Pushes.TryGetValue(bobAgent, out var bobView) && bobView.Single().SessionId == aliceAgent &&
            bobView.Single().Branch == "main", "The other session's connector is told about the overlap");
        Check((await tracker.CurrentAsync(bobAgent)).Single().Name == "alice-codex", "Both sides list the overlap");

        // Same person, another project, another repository, or someone outside the project: no overlap.
        var aliceSecond = await Register(aliceConnection, alice, "alice-claude");
        Check((await Report(aliceConnection, aliceSecond, "main", "src/app.cs"))!.All(x => x.SessionId != aliceAgent),
            "A person's own agents are not warned about each other");
        var bobBeta = await Register(bobConnection, bob, "bob-beta", project: "beta");
        Check((await Report(bobConnection, bobBeta, "main", "src/app.cs"))!.Count == 0, "Other projects are not compared");
        var bobOtherRepo = await Register(bobConnection, bob, "bob-fork");
        Check((await tracker.ReportAsync(bobConnection, new ActivityReport(bobOtherRepo, "github.com/team/other", "main",
            ["src/app.cs"])))!.Count == 0, "Other repositories are not compared");
        var outsiderAgent = await Register(outsiderConnection, outsider, "carol-codex");
        Check((await Report(outsiderConnection, outsiderAgent, "main", "src/app.cs"))!.Count == 0,
            "A session naming a project its owner isn't a member of learns nothing");
        Check(publisher.Warnings.Count == 2 && publisher.Warnings.Last().Second.Name is "bob-codex" or "alice-codex" &&
            publisher.Warnings.Last().First.Name == "alice-claude", "Only the new teammate pair (alice-claude, bob) warned");

        // A session that switches to Solo stops being compared at once, before its next report.
        await Register(aliceConnection, alice, "alice-claude", mode: "solo", id: aliceSecond);
        Check((await tracker.CurrentAsync(bobAgent)).All(x => x.SessionId != aliceSecond),
            "A session now in Solo mode drops out of overlaps");
        await tracker.ForgetAsync(aliceSecond);

        // Dedupe: repeats are quiet, new files warn again, shrinking is quiet, clearing starts over.
        int before = publisher.Warnings.Count;
        await Report(bobConnection, bobAgent, "feat/login", "src/app.cs", "src/login.cs");
        Check(publisher.Warnings.Count == before, "An unchanged overlap is not announced again");
        await Report(bobConnection, bobAgent, "feat/login", "src/app.cs", "src/login.cs", "README.md");
        var rewarn = publisher.Warnings.Last();
        Check(publisher.Warnings.Count == before + 1 && rewarn.NewFiles.SequenceEqual(["README.md"]) &&
            rewarn.Files.SequenceEqual(["README.md", "src/app.cs"]), "A file joining the overlap warns again with just the new file marked");
        Check(OverlapMessages.Warning(rewarn).Contains("1 new since the last warning"), "Repeat warning says what is new");
        await Report(bobConnection, bobAgent, "feat/login", "README.md");
        Check(publisher.Warnings.Count == before + 1, "A shrinking overlap is quiet");
        await Report(bobConnection, bobAgent, "feat/login", "src/app.cs", "README.md");
        Check(publisher.Warnings.Count == before + 1, "A file that left and rejoined without the overlap clearing is quiet");
        await Report(bobConnection, bobAgent, "feat/login", "src/login.cs");
        Check((await tracker.CurrentAsync(aliceAgent)).Count == 0 && publisher.Pushes[aliceAgent].Count == 0,
            "A cleared overlap is withdrawn from both sides");
        await Report(bobConnection, bobAgent, "feat/login", "src/app.cs");
        Check(publisher.Warnings.Count == before + 2, "After clearing, the overlap is announced again");

        // Disconnect clears that connection's snapshots and tells the teammates.
        Check((await tracker.CurrentAsync(aliceAgent)).Single().SessionId == bobAgent, "Overlap present before disconnect");
        await registry.DisconnectAsync(bobConnection);
        await tracker.DisconnectAsync(bobConnection);
        Check((await tracker.CurrentAsync(aliceAgent)).Count == 0 && publisher.Pushes[aliceAgent].Count == 0,
            "Disconnecting clears the snapshot and the teammate's overlap");
        Check((await tracker.CurrentAsync(bobAgent)).Count == 0, "The disconnected session keeps no state");
        // A null repository withdraws a snapshot.
        Check((await tracker.ReportAsync(aliceConnection, new ActivityReport(aliceAgent)))!.Count == 0, "Withdrawal accepted");

        bool rejected = false;
        try { await tracker.ReportAsync(aliceConnection, new ActivityReport(aliceAgent, repo, "main",
            Enumerable.Range(0, OverlapTracker.MaxFiles + 1).Select(i => $"f{i}").ToArray())); }
        catch (JsonException) { rejected = true; }
        Check(rejected, "Reports above the file cap are rejected");
        rejected = false;
        try { await tracker.ReportAsync(aliceConnection, new ActivityReport(aliceAgent, repo, "main", ["bad\npath"])); }
        catch (JsonException) { rejected = true; }
        Check(rejected, "Control characters in paths are rejected");

        // The post stays within one Discord message and pings nobody by itself (mentions are disabled on send).
        var many = Enumerable.Range(0, 400).Select(i => $"src/module{i}/really/long/file/name{i}.cs").ToArray();
        string text = OverlapMessages.Warning(new("alpha", repo,
            new(aliceAgent, "alice`codex", "111", "codex", "main"), new(bobAgent, "bob", "222", "claude", null),
            many, many));
        Check(text.Length <= 2000 && text.Contains("<@111>") && text.Contains("branch `main`") &&
            text.Contains("unknown branch") && text.Contains("… and ") && text.Contains("400 files") &&
            !text.Contains("alice`codex"), "Warning text is bounded, names both agents and branches");

        Console.WriteLine("Overlap warning checks passed.");
    }
}

/// <summary>Records warnings; with a router (the loopback test host) it also delivers session.overlaps notices.</summary>
sealed class RecordingOverlapPublisher(AgentRouter? router = null) : IOverlapPublisher
{
    public ConcurrentQueue<OverlapWarning> Warnings { get; } = new();
    public ConcurrentDictionary<Guid, IReadOnlyList<SessionOverlap>> Pushes { get; } = new();

    public ValueTask WarnAsync(OverlapWarning warning)
    {
        Warnings.Enqueue(warning);
        return ValueTask.CompletedTask;
    }

    public ValueTask PushAsync(Guid connectionId, Guid sessionId, IReadOnlyList<SessionOverlap> overlaps)
    {
        Pushes[sessionId] = overlaps;
        if (router is not null)
            _ = router.NotifyConnectionAsync(connectionId, "session.overlaps", new { sessionId, overlaps });
        return ValueTask.CompletedTask;
    }
}
