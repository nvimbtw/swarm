using DiscordBot.Commands;
using Microsoft.Data.Sqlite;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

static class SessionLifecycleChecks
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
        var registry = new SessionRegistry(new SessionRepository(database));
        var requests = new WorkRequestRepository(database);
        var identity = new InstallationIdentity("owner", "machine", "laptop");

        // A reconnecting conversation re-registers its stable ID: one row, updated, history attached.
        var sessionId = Guid.NewGuid();
        var first = new SessionRegistration(sessionId, "Swarm-t3", "swarm", "t3", "solo", Control: true);
        await registry.RegisterAsync(Guid.NewGuid(), identity, first);
        var requestId = Guid.NewGuid();
        await requests.CreateWorkRequestAsync(requestId, "owner", new(sessionId, "before reconnect"));
        await registry.DisconnectAsync(Guid.Empty); // Unrelated transport: no effect.
        var oldConnection = registry.List("owner").Single().ConnectionId;
        await registry.DisconnectAsync(oldConnection);
        Check(registry.List("owner").Length == 0, "Transport loss removes the live registration");
        Check(await Scalar(database, "SELECT ConnectionState FROM Session WHERE ID=$id", sessionId) as string == "disconnected",
            "The row is kept as disconnected while the conversation is away");
        await registry.RegisterAsync(Guid.NewGuid(), identity,
            first with { Name = "Renamed", Control = false, Mode = "swarm", Model = "claude-opus-5-5" });
        Check((long)(await Scalar(database, "SELECT COUNT(*) FROM Session WHERE ID=$id", sessionId))! == 1,
            "Re-registering the same session ID never duplicates the row");
        Check(await Scalar(database, "SELECT SessionName || '|' || Control || '|' || Mode || '|' || ConnectionState " +
            "FROM Session WHERE ID=$id", sessionId) as string == "Renamed|0|swarm|connected",
            "Re-registration updates name, control, mode and connection state");
        Check((long)(await Scalar(database, "SELECT COUNT(*) FROM WorkRequest WHERE TargetSessionID=$id", sessionId))! == 1,
            "Request history stays attached to the stable session");
        Check(registry.List("owner").Single().Model == "claude-opus-5-5", "The live registration carries the model");
        bool takeover = false;
        try { await registry.RegisterAsync(Guid.NewGuid(), identity with { OwnerId = "other" }, first); }
        catch (InvalidOperationException) { takeover = true; }
        Check(takeover, "A stable ID cannot be claimed by another owner");

        // Picker labels: name · model · machine within Discord's 100-character limit.
        Check(SessionAutocompleteChoices.ModelLabel("claude-opus-5-5") == "opus-5.5", "Claude model ids are shortened");
        Check(SessionAutocompleteChoices.ModelLabel("claude-sonnet-4-5-20250929") == "sonnet-4.5", "Date suffix is dropped");
        Check(SessionAutocompleteChoices.ModelLabel("gpt-6.2-sol") == "gpt-6.2-sol", "Other models are shown as reported");
        RegisteredSession Live(string name, string? model, string harness = "t3", string machine = "laptop") =>
            new(Guid.NewGuid(), Guid.NewGuid(), identity with { MachineName = machine }, name, "swarm", harness, "solo",
                DateTimeOffset.UtcNow, true, model);
        var t3 = Live("Swarm-t3", "claude-opus-5-5");
        Check(SessionAutocompleteChoices.Label(t3) == "Swarm-t3 · opus-5.5 · laptop", "Label shows model and machine");
        Check(SessionAutocompleteChoices.Label(Live("Swarm-codex", null, "codex")) == "Swarm-codex · codex · laptop",
            "Harness stands in when no model is reported");
        var long1 = Live(new string('n', 80), new string('m', 100), machine: new string('x', 64));
        var choices = SessionAutocompleteChoices.FromSessions([long1, Live(long1.Name, long1.Model, machine: long1.Identity.MachineName)], null).ToArray();
        Check(choices.All(c => c.Name.Length <= 100), "Choice names never exceed Discord's limit");
        Check(choices.Select(c => c.Name).Distinct().Count() == 2, "Identical labels are disambiguated with a short ID");
        var codex = Live("Swarm-codex", "gpt-6.2-sol", "codex");
        Check(SessionAutocompleteChoices.FromSessions([t3, codex], "opus").Single().StringValue == t3.SessionId.ToString(),
            "Typing a model filters the picker");

        // Typed text instead of a picked choice resolves only when it is unambiguous.
        Check(SessionAutocompleteChoices.Resolve([t3, codex], t3.SessionId.ToString()) == t3, "Picked choice resolves");
        Check(SessionAutocompleteChoices.Resolve([t3, codex], "swarm-t3") == t3, "A typed session name resolves");
        Check(SessionAutocompleteChoices.Resolve([t3, codex], "Swarm-t3 · opus-5.5 · laptop") == t3, "A typed label resolves");
        Check(SessionAutocompleteChoices.Resolve([t3, Live("Swarm-t3", "gpt-6.2-sol")], "Swarm-t3") is null,
            "An ambiguous name is rejected");
        Check(SessionAutocompleteChoices.Resolve([codex], t3.SessionId.ToString()) is null,
            "An ID that is not offered (offline or not allowed) is rejected");
        Check(SessionAutocompleteChoices.Resolve([t3], "Swarm") is null, "Partial text never selects a session");
        Console.WriteLine("Session lifecycle, picker label and selection checks passed.");
    }

    static async Task<object?> Scalar(DatabaseService database, string sql, Guid id)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString());
        return await command.ExecuteScalarAsync();
    }
}
