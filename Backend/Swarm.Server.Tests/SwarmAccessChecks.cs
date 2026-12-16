using System.Text.Json;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

/// <summary>Who may prompt a session: Solo is owner only; Swarm adds active members of the session's project.</summary>
static class SwarmAccessChecks
{
    public static async Task RunAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:Name"] = "Alpha Project",
                ["Workspace:Projects:0:GuildId"] = "10",
                ["Workspace:Projects:0:MemberDiscordIds:0"] = "owner",
                ["Workspace:Projects:0:MemberDiscordIds:1"] = "member",
                ["Workspace:Projects:0:MemberDiscordIds:2"] = "former",
                ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "20",
                ["Workspace:Projects:1:MemberDiscordIds:0"] = "outsider",
                // "orphan" exists but its owner below is not a member of that server.
                ["Workspace:Projects:2:Key"] = "orphan", ["Workspace:Projects:2:GuildId"] = "30",
                ["Workspace:Projects:2:MemberDiscordIds:0"] = "member"
            }).Build());
        await Execute(database, """
            UPDATE Member SET LeftAt='2026-01-01T00:00:00Z'
            WHERE UserID=(SELECT ID FROM "User" WHERE DiscordUserID='former');
            """);

        var registry = new SessionRegistry(new SessionRepository(database));
        var connection = Guid.NewGuid();
        var owner = new InstallationIdentity("owner", "machine", "Laptop");
        SessionRegistration Session(string project, string mode) =>
            new(Guid.NewGuid(), $"{project}-{mode}", project, "codex", mode, Control: true);
        var swarm = Session("alpha", "swarm");
        var solo = Session("alpha", "solo");
        var unprovisioned = Session("no-such-project", "swarm");
        var ownerNotMember = Session("orphan", "swarm");
        foreach (var registration in new[] { swarm, solo, unprovisioned, ownerNotMember })
            await registry.RegisterAsync(connection, owner, registration);

        async Task<SessionAccessResult> Access(string user, SessionRegistration session) =>
            (await registry.CheckAccessAsync(user, session.SessionId)).Result;
        async Task<HashSet<Guid>> Offered(string user) =>
            (await registry.AvailableAsync(user)).Select(x => x.SessionId).ToHashSet();

        // Owner can always prompt their own sessions, whatever the mode or project state.
        foreach (var session in new[] { swarm, solo, unprovisioned, ownerNotMember })
            Check(await Access("owner", session) == SessionAccessResult.Allowed, "Owner may prompt " + session.Name);
        Check((await Offered("owner")).SetEquals(new[] { swarm.SessionId, solo.SessionId,
            unprovisioned.SessionId, ownerNotMember.SessionId }), "Owner's picker lists all own sessions");

        // Swarm: active project members only.
        var memberAccess = await registry.CheckAccessAsync("member", swarm.SessionId);
        Check(memberAccess.Allowed && memberAccess.ProjectName == "Alpha Project", "Active project member may prompt Swarm");
        var outsider = await registry.CheckAccessAsync("outsider", swarm.SessionId);
        Check(outsider.Result == SessionAccessResult.NotProjectMember &&
            outsider.Code == "swarm_project_member_required" &&
            outsider.Explanation.Contains("Swarm mode for project **Alpha Project**") &&
            outsider.Explanation.Contains("you're not one"), "Member of another server is refused with an explanation");
        Check(await Access("stranger", swarm) == SessionAccessResult.NotProjectMember, "Unknown Discord user is refused");
        Check(await Access("former", swarm) == SessionAccessResult.NotProjectMember, "Inactive (left) member is refused");

        // Solo: unchanged, owner only, existence not revealed.
        var soloMember = await registry.CheckAccessAsync("member", solo.SessionId);
        Check(soloMember.Result == SessionAccessResult.Unavailable &&
            soloMember.Code == "session_unavailable_or_not_allowed", "Solo rejects even project members");

        // Projects that aren't set up fall back to owner only.
        var noProject = await registry.CheckAccessAsync("member", unprovisioned.SessionId);
        Check(noProject.Result == SessionAccessResult.ProjectNotSetUp &&
            noProject.Code == "swarm_project_not_set_up_owner_only", "Unprovisioned project is owner only");
        Check(await Access("member", ownerNotMember) == SessionAccessResult.ProjectNotSetUp,
            "Project whose owner is not an active member is owner only");

        // Pickers offer exactly what the server-side check allows.
        Check((await Offered("member")).SetEquals(new[] { swarm.SessionId }), "Member's picker offers only the Swarm session");
        foreach (var user in new[] { "outsider", "former", "stranger" })
            Check((await Offered(user)).Count == 0, user + "'s picker offers nothing");

        // Membership is read live: revoking takes effect without re-registration.
        await Execute(database, """
            UPDATE Member SET LeftAt='2026-02-01T00:00:00Z'
            WHERE UserID=(SELECT ID FROM "User" WHERE DiscordUserID='member') AND
                ServerID=(SELECT ServerID FROM Project WHERE Key='alpha');
            """);
        Check(await Access("member", swarm) == SessionAccessResult.NotProjectMember, "Revoked member is refused at once");
        Check((await Offered("member")).Count == 0, "Revoked member's picker is empty");
        await Execute(database, "UPDATE Member SET LeftAt=NULL WHERE UserID=(SELECT ID FROM \"User\" WHERE DiscordUserID='member');");

        // Owner leaving the project's server drops the session back to owner only.
        await Execute(database, """
            UPDATE Member SET LeftAt='2026-03-01T00:00:00Z'
            WHERE UserID=(SELECT ID FROM "User" WHERE DiscordUserID='owner');
            """);
        Check(await Access("member", swarm) == SessionAccessResult.ProjectNotSetUp, "Owner who left: owner only");
        Check(await Access("owner", swarm) == SessionAccessResult.Allowed, "Owner who left can still prompt their session");
        await Execute(database, "UPDATE Member SET LeftAt=NULL WHERE UserID=(SELECT ID FROM \"User\" WHERE DiscordUserID='owner');");

        // @swarm resolves a stored default through the same check: a default is no grant.
        var defaults = new WorkerDefaults(new WorkerDefaultRepository(database), registry);
        const ulong channel = 42;
        foreach (var user in new[] { "member", "outsider", "former" })
            await defaults.SetAsync(user, channel, WorkerScope.Here, swarm.SessionId);
        await defaults.SetAsync("member", channel, WorkerScope.Everywhere, solo.SessionId);
        var memberWork = await defaults.ResolveAsync("member", channel);
        Check(memberWork.Status == WorkerResolutionStatus.Ready && memberWork.Session?.SessionId == swarm.SessionId,
            "@swarm: member's Swarm default is ready");
        var outsiderWork = await defaults.ResolveAsync("outsider", channel);
        Check(outsiderWork is { Status: WorkerResolutionStatus.NotAllowed, Session: null } &&
            outsiderWork.Explanation.Contains("Swarm mode for project **Alpha Project**"),
            "@swarm: non-member's Swarm default is refused with the project explanation");
        Check((await defaults.ResolveAsync("former", channel)).Status == WorkerResolutionStatus.NotAllowed,
            "@swarm: inactive member's Swarm default is refused");
        await defaults.ClearAsync("member", channel, WorkerScope.Here);
        Check((await defaults.ResolveAsync("member", 7)).Status == WorkerResolutionStatus.NotAllowed,
            "@swarm: member's Solo default (someone else's session) is refused");
        Check(await defaults.DescribeAsync("outsider", (await defaults.GetAsync("outsider", channel)).Here!) ==
            "connected, but not available to you", "/setup-worker show: non-member sees the default as unavailable");

        // The router enforces the same decision when delivering prompts.
        var router = new AgentRouter(registry, new TestAgentSink(), new WorkRequestRepository(database));
        router.Connect(connection, async (message, _) =>
        {
            var json = JsonSerializer.SerializeToElement(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var payload = json.GetProperty("payload");
            await router.AcceptAsync(connection, "agent.reply", JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(),
                sessionId = payload.GetProperty("sessionId").GetGuid(), status = "queued"
            }));
        }, () => true);
        async Task<string> Submit(string sender, SessionRegistration session)
        {
            try { return (await router.SubmitAsync(new(sender, 1), new(session.SessionId, "hi"))).Status; }
            catch (AgentRequestException error) { return error.Message; }
        }
        Check(await Submit("owner", solo) == "queued", "Router: owner prompts Solo");
        Check(await Submit("member", swarm) == "queued", "Router: member prompts Swarm");
        Check(await Submit("outsider", swarm) == "swarm_project_member_required", "Router: non-member refused");
        Check(await Submit("former", swarm) == "swarm_project_member_required", "Router: inactive member refused");
        Check(await Submit("member", solo) == "session_unavailable_or_not_allowed", "Router: Solo refuses members");
        Check(await Submit("member", unprovisioned) == "swarm_project_not_set_up_owner_only", "Router: no project, owner only");
        Check(await Scalar(database, $"""
            SELECT COUNT(*) FROM WorkRequest w JOIN Member m ON m.ID=w.RequesterMemberID
            WHERE w.TargetSessionID='{swarm.SessionId}';
            """) == 1, "Member's Swarm prompt is attributed to their Member row");

        Console.WriteLine("Swarm mode membership checks passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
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
