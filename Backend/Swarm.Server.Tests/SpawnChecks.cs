using System.Collections.Concurrent;
using System.Text.Json;
using DiscordBot.Commands;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

/// <summary>/spawn: owner-only machines, the agent.spawn exchange, registration and default worker.</summary>
static class SpawnChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        var registry = new SessionRegistry(new SessionRepository(database));
        var router = new AgentRouter(registry, new NullSink(), new WorkRequestRepository(database));
        var spawner = new AgentSpawner(router, registry);
        var defaults = new WorkerDefaults(new WorkerDefaultRepository(database), registry);
        var owner = new InstallationIdentity("owner", "machine-1", "laptop");
        var stranger = new InstallationIdentity("stranger", "machine-9", "their-desktop");

        // Machines: only the caller's own authenticated sockets, one per machine.
        var laptop = Guid.NewGuid();
        var sent = new ConcurrentQueue<JsonElement>();
        Func<JsonElement, Task>? onSend = null;
        router.Connect(laptop, async (message, _) =>
        {
            var json = JsonSerializer.SerializeToElement(message, Json);
            sent.Enqueue(json);
            if (onSend is not null) await onSend(json);
        }, () => true, owner);
        var theirs = Guid.NewGuid();
        router.Connect(theirs, (_, _) => Task.CompletedTask, () => true, stranger);
        router.Connect(Guid.NewGuid(), (_, _) => Task.CompletedTask, () => false, owner with { MachineId = "revoked" });
        router.Connect(Guid.NewGuid(), (_, _) => Task.CompletedTask, () => true); // Test transports without identity.
        var mine = router.Machines("owner");
        Check(mine.Length == 1 && mine[0].ConnectionId == laptop && mine[0].MachineName == "laptop",
            "Machines lists only the caller's authenticated connectors");
        Check(spawner.ResolveMachine("owner", null).ConnectionId == laptop, "The only machine is the default");
        Check(spawner.ResolveMachine("owner", "LAPTOP").ConnectionId == laptop, "A machine can be named");
        Check(Code(() => spawner.ResolveMachine("owner", "their-desktop")) == "machine_not_found",
            "Another member's machine is never resolved, even by name");
        Check(Code(() => spawner.ResolveMachine("owner", "machine-9")) == "machine_not_found",
            "Another member's machine is never resolved, even by ID");
        Check(Code(() => spawner.ResolveMachine("nobody", null)) == "no_connected_machine", "No machine is explained");
        var desktop = Guid.NewGuid();
        router.Connect(desktop, (_, _) => Task.CompletedTask, () => true, owner with { MachineId = "machine-2", MachineName = "desktop" });
        Check(Code(() => spawner.ResolveMachine("owner", null)) == "choose_a_machine", "Several machines need a choice");
        Check(spawner.ResolveMachine("owner", "machine-2").ConnectionId == desktop, "A machine can be chosen by ID");

        // Owner only, in any mode: the router refuses a socket owned by someone else before sending.
        foreach (var mode in new[] { "solo", "swarm" })
        {
            var refused = await CodeAsync(() => spawner.SpawnAsync("owner", new(theirs, "machine-9", "their-desktop"),
                new("t3", "/home/them", mode)));
            Check(refused == "spawn_owner_only", $"A member cannot spawn on someone else's machine ({mode})");
        }
        Check(sent.IsEmpty, "A refused spawn sends nothing to any connector");

        // Validation that needs no machine.
        foreach (var (request, code) in new (SpawnRequest, string)[] {
            (new("claude", "/p"), "claude_spawn_unsupported_start_claude_code_locally"),
            (new("t3", "relative/path"), "spawn_path_must_be_absolute"),
            (new("t3", "~/project"), "spawn_path_must_be_absolute"),
            (new("codex", "/p\n/q"), "spawn_path_invalid"),
            (new("t3", "/p", Reasoning: "high"), "t3_effort_requires_model"),
            (new("codex", "/p", Mode: "team"), "invalid_request") })
            Check(Code(() => AgentSpawner.Validate(request)) == code, $"Spawn validation rejects with {code}");
        AgentSpawner.Validate(new("codex", @"C:\work\project", Reasoning: "high"));

        // A successful spawn: the connector registers the session, then replies on the same socket.
        var sessionId = Guid.NewGuid();
        onSend = async message =>
        {
            Check(message.GetProperty("type").GetString() == "agent.spawn", "Spawn sends agent.spawn");
            var payload = message.GetProperty("payload");
            Check(payload.GetProperty("senderId").GetString() == "owner" &&
                payload.GetProperty("path").GetString() == "/home/me/project" &&
                payload.GetProperty("harness").GetString() == "codex" &&
                payload.GetProperty("reasoning").GetString() == "high",
                "agent.spawn carries the verified sender, typed path, harness and effort");
            Check(message.GetProperty("id").GetString() == payload.GetProperty("requestId").GetString(),
                "The envelope ID is the request ID");
            await registry.RegisterAsync(laptop, owner, new(sessionId, "project-codex", "swarm", "codex", "swarm",
                Control: true, Model: "gpt-5.5"));
            var reply = JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(), status = "spawned", sessionId,
                mcp = new { ready = true, state = "enabled" }
            }, Json);
            router.AcceptSpawnReply(desktop, reply); // Another connection cannot answer.
            router.AcceptSpawnReply(laptop, reply);
        };
        var outcome = await spawner.SpawnAsync("owner", spawner.ResolveMachine("owner", "laptop"),
            new("codex", "/home/me/project", "swarm", "gpt-5.5", "high"));
        Check(outcome.SessionId == sessionId && outcome.Name == "project-codex" && outcome.Model == "gpt-5.5" &&
            outcome.McpReady && outcome.Mode == "swarm" && outcome.Machine.MachineName == "laptop",
            "The outcome is taken from the live registration and the connector's MCP state");
        Check(SpawnCommand.Summary(outcome, "/home/me/project") is var summary && summary.Contains("project-codex") &&
            summary.Contains("codex") && summary.Contains("gpt-5.5") && summary.Contains("laptop") &&
            summary.Contains("/home/me/project") && summary.Contains("MCP: ready"),
            "The Discord summary names the agent, harness, model, machine and folder");
        Check((await registry.AvailableAsync("owner")).Any(x => x.SessionId == sessionId),
            "The spawned session is in the owner's pickers");

        // Default worker: the same store /setup-worker uses, so @swarm resolves to the new agent.
        await defaults.SetAsync("owner", 555, WorkerScope.Here, outcome.SessionId);
        var resolved = await defaults.ResolveAsync("owner", 555);
        Check(resolved is { Status: WorkerResolutionStatus.Ready } && resolved.Session!.SessionId == sessionId,
            "The spawned agent becomes the default worker here");

        // Failures: plain, and started-but-not-connected; a T3 error keeps T3's own text.
        onSend = message =>
        {
            var payload = message.GetProperty("payload");
            object reply = payload.GetProperty("path").GetString() switch
            {
                "/started" => new { requestId = payload.GetProperty("requestId").GetGuid(), status = "failed",
                    error = "spawn_registration_failed", started = true },
                _ => new { requestId = payload.GetProperty("requestId").GetGuid(), status = "failed",
                    error = "t3_path_not_in_a_t3_project: No T3 Code project matches '/x'." }
            };
            router.AcceptSpawnReply(laptop, JsonSerializer.SerializeToElement(reply, Json));
            return Task.CompletedTask;
        };
        var machine = spawner.ResolveMachine("owner", "laptop");
        var plain = await Error(() => spawner.SpawnAsync("owner", machine, new("t3", "/x")));
        Check(!plain.Started && SpawnCommand.Failure(plain) is var text && text.StartsWith("Not started:") &&
            text.Contains("`t3_path_not_in_a_t3_project`") && text.Contains("No T3 Code project matches"),
            "A refused start is reported with its code and T3's message");
        var partial = await Error(() => spawner.SpawnAsync("owner", machine, new("t3", "/started")));
        Check(partial.Started && SpawnCommand.Failure(partial).Contains("was started on your machine"),
            "A started but unconnected conversation is reported honestly");

        // Lost connection while waiting: unconfirmed, never retried.
        onSend = async _ => await router.DisconnectAsync(laptop);
        Check(await CodeAsync(() => spawner.SpawnAsync("owner", machine, new("codex", "/p"))) ==
            "spawn_unconfirmed_check_your_machine", "A lost connection leaves the spawn unconfirmed");
        Check(router.Machines("owner").All(x => x.ConnectionId != laptop), "A disconnected machine leaves the list");

        // Options: a short exchange that never fails autocomplete.
        router.Connect(laptop, (message, _) =>
        {
            var json = JsonSerializer.SerializeToElement(message, Json);
            router.AcceptSpawnReply(laptop, JsonSerializer.SerializeToElement(new
            {
                requestId = json.GetProperty("payload").GetProperty("requestId").GetGuid(), status = "available",
                models = new[] { new { id = "gpt-5.5", name = "GPT-5.5", reasoning = new[] { "low", "high" } } }
            }, Json));
            return Task.CompletedTask;
        }, () => true, owner);
        var models = await spawner.ModelsAsync("owner", spawner.ResolveMachine("owner", "laptop"), "codex");
        Check(models.Single().Id == "gpt-5.5" && models.Single().Reasoning.SequenceEqual(["low", "high"]),
            "Model choices come from the machine's Codex catalog");
        Check((await spawner.ModelsAsync("stranger", spawner.ResolveMachine("owner", "laptop"), "codex")).Count == 0,
            "Another member cannot read a machine's options");
        Check(SpawnOptionsAutocomplete.Harness("1") == "codex" && SpawnOptionsAutocomplete.Harness("t3") == "t3" &&
            SpawnOptionsAutocomplete.Harness("claude") is null, "Autocomplete reads the harness choice");
        Console.WriteLine("/spawn checks passed.");
    }

    static string Code(Action action)
    {
        try { action(); }
        catch (SpawnException error) { return error.Message; }
        return "none";
    }

    static async Task<string> CodeAsync(Func<Task> action) => (await Error(action)).Message;

    static async Task<SpawnException> Error(Func<Task> action)
    {
        try { await action(); }
        catch (SpawnException error) { return error; }
        return new SpawnException("none");
    }

    sealed class NullSink : IAgentEventSink
    {
        public ValueTask PublishAsync(AgentDestination destination, AgentEvent update) => ValueTask.CompletedTask;
    }
}
