using Microsoft.Data.Sqlite;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

static class WorkerDefaultChecks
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
        await new CreateDatabase(database).InitializeAsync(); // Idempotent on an existing database.
        var registry = new SessionRegistry(new SessionRepository(database));
        var defaults = new WorkerDefaults(new WorkerDefaultRepository(database), registry);
        var identity = new InstallationIdentity("owner", "machine", "laptop");
        const ulong channel = 111, thread = 222, elsewhere = 333;

        var connection = Guid.NewGuid();
        var t3 = new SessionRegistration(Guid.NewGuid(), "Swarm-t3", "swarm", "t3", "solo", Control: true);
        var codex = t3 with { SessionId = Guid.NewGuid(), Name = "Swarm-codex", Harness = "codex" };
        await registry.RegisterAsync(connection, identity, t3);
        await registry.RegisterAsync(connection, identity, codex);

        // No default at all.
        var none = await defaults.ResolveAsync("owner", channel);
        Check(none.Status == WorkerResolutionStatus.NoDefault && none.Session is null &&
            none.Explanation.Contains("/setup-worker"), "No default errors with a /setup-worker hint");

        // Set and show per scope.
        await defaults.SetAsync("owner", channel, WorkerScope.Everywhere, codex.SessionId);
        await defaults.SetAsync("owner", thread, WorkerScope.Here, t3.SessionId);
        var shown = await defaults.GetAsync("owner", thread);
        Check(shown.Here?.SessionId == t3.SessionId && shown.Here.ChannelId == thread.ToString() &&
            shown.Everywhere?.SessionId == codex.SessionId && shown.Everywhere.ChannelId is null,
            "Show returns the thread default and the personal default");
        var shownElsewhere = await defaults.GetAsync("owner", elsewhere);
        Check(shownElsewhere.Here is null && shownElsewhere.Everywhere?.SessionId == codex.SessionId,
            "A channel default only applies to its own channel");
        Check(await defaults.DescribeAsync("owner", shown.Here!) == "online", "Show reports a connected default as online");
        Check((await defaults.GetAsync("stranger", thread)) is (null, null), "Defaults are per user");

        // Resolution order: channel/thread first, then personal.
        var inThread = await defaults.ResolveAsync("owner", thread);
        Check(inThread is { Status: WorkerResolutionStatus.Ready, Scope: WorkerScope.Here } &&
            inThread.Session!.SessionId == t3.SessionId, "The thread default wins over the personal default");
        var inOther = await defaults.ResolveAsync("owner", elsewhere);
        Check(inOther is { Status: WorkerResolutionStatus.Ready, Scope: WorkerScope.Everywhere } &&
            inOther.Session!.SessionId == codex.SessionId, "Without a channel default the personal default applies");

        // Setting again replaces (unique per user+channel, including the NULL personal scope).
        await defaults.SetAsync("owner", elsewhere, WorkerScope.Everywhere, t3.SessionId);
        await defaults.SetAsync("owner", thread, WorkerScope.Here, codex.SessionId);
        Check((long)(await Scalar(database, "SELECT COUNT(*) FROM WorkerDefault"))! == 2,
            "Re-setting a scope updates its row instead of adding one");
        Check((await defaults.GetAsync("owner", thread)) is { Here.SessionId: var h, Everywhere.SessionId: var e } &&
            h == codex.SessionId && e == t3.SessionId, "Re-setting replaces the stored session");
        bool duplicateRejected = false;
        try { await Execute(database, "INSERT INTO WorkerDefault (UserID, DiscordChannelID, SessionID, CreatedAt, UpdatedAt) " +
            "SELECT UserID, NULL, SessionID, CreatedAt, UpdatedAt FROM WorkerDefault WHERE DiscordChannelID IS NULL"); }
        catch (SqliteException) { duplicateRejected = true; }
        Check(duplicateRejected, "The partial unique index rejects a second personal default");

        // Offline thread default: error naming it, no fallback to the (online) personal default.
        await registry.DisconnectAsync(connection);
        await registry.RegisterAsync(connection, identity, t3);
        var offline = await defaults.ResolveAsync("owner", thread);
        Check(offline is { Status: WorkerResolutionStatus.Offline, Scope: WorkerScope.Here, Session: null, Name: "Swarm-codex" },
            "An offline thread default does not fall through to the online personal default");
        Check(offline.Explanation.Contains("Swarm-codex") && offline.Explanation.Contains("offline"),
            "The error names the offline default worker");
        Check(await defaults.DescribeAsync("owner", (await defaults.GetAsync("owner", thread)).Here!) == "offline",
            "Show reports a disconnected default as offline");

        // Offline personal default: error, never another connected session.
        await defaults.ClearAsync("owner", elsewhere, WorkerScope.Everywhere);
        await defaults.SetAsync("owner", elsewhere, WorkerScope.Everywhere, codex.SessionId);
        var offlinePersonal = await defaults.ResolveAsync("owner", elsewhere);
        Check(offlinePersonal is { Status: WorkerResolutionStatus.Offline, Scope: WorkerScope.Everywhere, Session: null },
            "An offline personal default errors even though another session is connected");

        // A reconnect keeps the stable session ID, so the default works again.
        await registry.RegisterAsync(connection, identity, codex);
        Check((await defaults.ResolveAsync("owner", thread)).Session?.SessionId == codex.SessionId,
            "Defaults survive reconnects of the same session ID");

        // A connected session the caller may no longer prompt is reported, not used.
        await registry.RegisterAsync(connection, identity, codex with { Control = false });
        Check((await defaults.ResolveAsync("owner", thread)).Status == WorkerResolutionStatus.NotAllowed,
            "A registered but unusable default is reported as not available");

        // Clear per scope.
        Check(await defaults.ClearAsync("owner", thread, WorkerScope.Here), "Clearing the thread default removes it");
        Check(!await defaults.ClearAsync("owner", thread, WorkerScope.Here), "Clearing twice reports nothing to clear");
        Check((await defaults.GetAsync("owner", thread)) is { Here: null, Everywhere: not null },
            "Clearing here keeps the personal default");
        Check((await defaults.ResolveAsync("owner", thread)).Scope == WorkerScope.Everywhere,
            "After clearing the thread default, the personal default applies");
        Check(await defaults.ClearAsync("owner", thread, WorkerScope.Everywhere), "Clearing everywhere removes it");
        Check((await defaults.ResolveAsync("owner", thread)).Status == WorkerResolutionStatus.NoDefault,
            "With both cleared there is no default");

        // Deleting a session removes the defaults that point at it.
        await defaults.SetAsync("owner", channel, WorkerScope.Here, t3.SessionId);
        await Execute(database, $"DELETE FROM WorkRequest WHERE TargetSessionID='{t3.SessionId}'; DELETE FROM Session WHERE ID='{t3.SessionId}'");
        Check((long)(await Scalar(database, "SELECT COUNT(*) FROM WorkerDefault"))! == 0, "ON DELETE CASCADE removes defaults");
        Console.WriteLine("Worker default (/setup-worker, @swarm) checks passed.");
    }

    static async Task<object?> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    static async Task Execute(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
