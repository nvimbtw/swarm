using System.Text.Json;
using Swarm.Server.Classi;
using static Swarm.Server.Connections.AgentRouter;

namespace Swarm.Server.Connections;

/// <summary>What <c>/spawn</c> asks a connector to start. Paths and harness IDs stay on the machine.</summary>
public sealed record SpawnRequest(string Harness, string Path, string Mode = "solo", string? Model = null,
    string? Reasoning = null, string? Name = null, string? Project = null);

/// <summary>A started and registered conversation, as its connector reported it.</summary>
public sealed record SpawnOutcome(Guid SessionId, string Name, string Harness, string? Model, string Mode,
    string ProjectId, ConnectedMachine Machine, bool McpReady, string McpState, string? McpError,
    RegisteredSession? Session);

/// <param name="Started">True when the conversation exists on the machine but could not be connected.</param>
public sealed class SpawnException(string code, bool started = false) : Exception(code)
{
    public bool Started { get; } = started;
}

/// <summary>
/// <c>/spawn</c>: starts a new T3 Code or Codex conversation on the caller's own paired machine and connects
/// it like <c>swarm connect</c>. Only the machine's paired owner may do this, whatever the session mode.
/// </summary>
public sealed class AgentSpawner(AgentRouter agents, SessionRegistry registry)
{
    /// <summary>Longer than the connector's own 80 s bound for starting, registering and MCP setup.</summary>
    public static readonly TimeSpan SpawnTimeout = TimeSpan.FromSeconds(90);

    public static readonly string[] Harnesses = ["t3", "codex"];

    /// <summary>The caller's machine: by ID or unique name, or the only one when none is named.</summary>
    public ConnectedMachine ResolveMachine(string userId, string? machine)
    {
        var machines = agents.Machines(userId);
        if (string.IsNullOrWhiteSpace(machine))
            return machines.Length switch
            {
                0 => throw new SpawnException("no_connected_machine"),
                1 => machines[0],
                _ => throw new SpawnException("choose_a_machine")
            };
        var text = machine.Trim();
        var byId = machines.FirstOrDefault(x => x.MachineId == text);
        if (byId is not null) return byId;
        var byName = machines.Where(x => x.MachineName.Equals(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        return byName.Length == 1 ? byName[0]
            : throw new SpawnException(byName.Length == 0 ? "machine_not_found" : "choose_a_machine");
    }

    /// <summary>Checks that need no machine. The connector re-checks and validates the folder itself.</summary>
    public static void Validate(SpawnRequest request)
    {
        if (!Harnesses.Contains(request.Harness))
            throw new SpawnException(request.Harness == "claude" ? "claude_spawn_unsupported_start_claude_code_locally"
                : "harness_spawn_unsupported");
        if (request.Mode is not ("solo" or "swarm")) throw new SpawnException("invalid_request");
        var path = request.Path?.Trim() ?? "";
        if (path.Length is 0 or > 1024 || path.Any(char.IsControl)) throw new SpawnException("spawn_path_invalid");
        // The machine may be Linux, macOS or Windows; the connector checks the path against its own OS.
        bool absolute = path.StartsWith('/') || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            path[2] is '\\' or '/');
        if (!absolute) throw new SpawnException("spawn_path_must_be_absolute");
        if (!Valid(request.Model, 100) || !Valid(request.Reasoning, 40) || !Valid(request.Name, 80) ||
            !Valid(request.Project, 100)) throw new SpawnException("invalid_request");
        if (request.Harness == "t3" && request.Reasoning is not null && request.Model is null)
            throw new SpawnException("t3_effort_requires_model");
    }

    public async Task<SpawnOutcome> SpawnAsync(string userId, ConnectedMachine machine, SpawnRequest request,
        CancellationToken ct = default)
    {
        Validate(request);
        JsonElement reply;
        try
        {
            reply = await agents.SpawnExchangeAsync(userId, machine.ConnectionId, "agent.spawn", new Dictionary<string, object?>
            {
                ["harness"] = request.Harness,
                ["path"] = request.Path.Trim(),
                ["mode"] = request.Mode,
                ["model"] = request.Model,
                ["reasoning"] = request.Reasoning,
                ["name"] = request.Name,
                ["project"] = request.Project
            }, SpawnTimeout, ct);
        }
        catch (AgentRequestException error) { throw new SpawnException(error.Message); }

        string status = Text(reply, "status") ?? "unknown";
        if (status != "spawned")
            throw new SpawnException(Text(reply, "error") ?? "spawn_failed",
                reply.TryGetProperty("started", out var started) && started.ValueKind == JsonValueKind.True);
        if (!reply.TryGetProperty("sessionId", out var idElement) || !idElement.TryGetGuid(out var sessionId))
            throw new SpawnException("spawn_reply_invalid", started: true);

        // The connector registers before it replies; the registry is the source of truth for the rest.
        var session = registry.List(userId).FirstOrDefault(x => x.SessionId == sessionId);
        if (session is null || session.ConnectionId != machine.ConnectionId)
            throw new SpawnException("spawn_registration_failed", started: true);
        var mcp = reply.TryGetProperty("mcp", out var mcpElement) && mcpElement.ValueKind == JsonValueKind.Object
            ? mcpElement : default;
        return new(sessionId, session.Name, session.Harness, session.Model ?? Text(reply, "model"), session.Mode,
            session.ProjectId, machine,
            mcp.ValueKind == JsonValueKind.Object && mcp.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.True,
            (mcp.ValueKind == JsonValueKind.Object ? Text(mcp, "state") : null) ?? "unavailable",
            mcp.ValueKind == JsonValueKind.Object ? Text(mcp, "error") : null, session);
    }

    /// <summary>Model choices for autocomplete (Codex only; T3 takes free text). Empty when unavailable.</summary>
    public async Task<IReadOnlyList<(string Id, string[] Reasoning)>> ModelsAsync(string userId, ConnectedMachine machine,
        string harness, CancellationToken ct = default)
    {
        if (!Harnesses.Contains(harness)) return [];
        try
        {
            var reply = await agents.SpawnExchangeAsync(userId, machine.ConnectionId, "agent.spawn.options",
                new Dictionary<string, object?> { ["harness"] = harness }, TimeSpan.FromSeconds(12), ct);
            if (Text(reply, "status") != "available" || !reply.TryGetProperty("models", out var models) ||
                models.ValueKind != JsonValueKind.Array) return [];
            return models.EnumerateArray()
                .Where(m => m.ValueKind == JsonValueKind.Object && Text(m, "id") is { Length: > 0 and <= 100 })
                .Select(m => (Text(m, "id")!, m.TryGetProperty("reasoning", out var r) && r.ValueKind == JsonValueKind.Array
                    ? r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : []))
                .ToArray();
        }
        catch (AgentRequestException) { return []; }
    }

    private static bool Valid(string? value, int max) => value is null ||
        (!string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl));

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A short explanation for the Discord error reply; the code is shown with it.</summary>
    public static string Explain(string code)
    {
        var key = code.Split(':', 2)[0];
        var detail = code.Contains(':') ? code.Split(':', 2)[1].Trim() : null;
        string text = key switch
        {
            "no_connected_machine" => "You have no connected machine. Pair one with `/swarm-pair` and keep `swarm serve` running on it.",
            "choose_a_machine" => "You have more than one connected machine: choose one with the `machine` option.",
            "machine_not_found" or "machine_offline" => "That machine isn't one of your connected machines.",
            "spawn_owner_only" => "Only a machine's paired owner can start agents on it.",
            "spawn_path_invalid" => "That folder path isn't valid.",
            "spawn_path_must_be_absolute" => "Give the folder as an absolute path, such as `/home/you/project`.",
            "spawn_path_not_found" => "That folder doesn't exist on the machine.",
            "spawn_path_not_a_directory" => "That path is a file, not a folder.",
            "t3_cli_unknown_connect_a_t3_session_first" =>
                "Swarm doesn't know where T3 Code's CLI is on that machine. Connect any T3 thread with the swarm-connect skill once, or start `swarm serve` with `T3CODE_CLI_PATH` set.",
            "t3_path_not_in_a_t3_project" => "That folder isn't inside a T3 Code project. Add it as a project in T3 Code first.",
            "t3_effort_requires_model" => "T3 Code needs a `model` when you set `effort`.",
            "t3_start_failed" => "T3 Code refused to start the thread.",
            "t3_start_unconfirmed_check_t3" or "codex_start_unconfirmed_check_codex" or "spawn_unconfirmed_check_your_machine"
                or "spawn_unconfirmed_check_local_harness" =>
                "Swarm couldn't confirm the start. A conversation may have been created: check the machine before trying again.",
            "unsupported_model_or_reasoning" => "That model or effort isn't offered by the machine's Codex.",
            "codex_unavailable_check_daemon_socket" => "Swarm couldn't reach the Codex app-server daemon on that machine.",
            "claude_spawn_unsupported_start_claude_code_locally" =>
                "Claude Code can't be started from Discord: start it locally and connect it with the swarm-connect skill.",
            "installation_busy" or "connector_busy" => "That machine is busy. Try again in a moment.",
            _ => "Swarm couldn't start the agent."
        };
        return detail is { Length: > 0 } ? $"{text} T3 Code said: “{detail}”" : text;
    }
}
