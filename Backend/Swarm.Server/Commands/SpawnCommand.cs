using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Classi;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

/// <summary>Harnesses that can be started headless. Claude Code needs an interactive launch for Channels.</summary>
public enum SpawnHarness
{
    [SlashCommandChoice(Name = "t3")] T3,
    [SlashCommandChoice(Name = "codex")] Codex
}

public enum SpawnMode
{
    [SlashCommandChoice(Name = "solo")] Solo,
    [SlashCommandChoice(Name = "swarm")] Swarm
}

/// <summary>Whether the new agent becomes the caller's default worker, and where.</summary>
public enum SpawnDefault
{
    [SlashCommandChoice(Name = "here")] Here,
    [SlashCommandChoice(Name = "everywhere")] Everywhere,
    [SlashCommandChoice(Name = "no")] No
}

public sealed class SpawnCommand(AgentSpawner spawner, AgentRouter agents, WorkerDefaults defaults,
    ILogger<SpawnCommand> logger) : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("spawn", "Start a new agent conversation on your machine and connect it to Swarm")]
    public async Task Execute(
        [SlashCommandParameter(Name = "harness", Description = "t3 (T3 Code) or codex (Codex app-server)")]
            SpawnHarness harness,
        [SlashCommandParameter(Name = "path", Description = "Absolute folder on your machine, such as /home/you/project",
            MinLength = 1, MaxLength = 1024)] string path,
        [SlashCommandParameter(Name = "model", Description = "Model for the new conversation (default: the harness default)",
            AutocompleteProviderType = typeof(SpawnModelAutocomplete), MaxLength = 100)] string? model = null,
        [SlashCommandParameter(Name = "effort", Description = "Reasoning effort, such as high",
            AutocompleteProviderType = typeof(SpawnEffortAutocomplete), MaxLength = 40)] string? effort = null,
        [SlashCommandParameter(Name = "machine", Description = "Your machine (needed only when several are connected)",
            AutocompleteProviderType = typeof(SpawnMachineAutocomplete), MaxLength = 100)] string? machine = null,
        [SlashCommandParameter(Name = "mode", Description = "solo = only you can prompt it; swarm = project members too")]
            SpawnMode mode = SpawnMode.Solo,
        [SlashCommandParameter(Name = "prompt", Description = "First message; its result is posted here like /agent",
            MaxLength = 4000)] string? prompt = null,
        [SlashCommandParameter(Name = "default", Description = "Make it your default worker here (default), everywhere, or no")]
            SpawnDefault @default = SpawnDefault.Here,
        [SlashCommandParameter(Name = "name", Description = "Session name (default: <folder>-<harness>)",
            MaxLength = 80)] string? name = null,
        [SlashCommandParameter(Name = "project", Description = "Project label (default: the folder's Swarm settings or its name)",
            MaxLength = 100)] string? project = null)
    {
        var user = Context.User.Id.ToString();
        var request = new SpawnRequest(harness == SpawnHarness.T3 ? "t3" : "codex", path,
            mode == SpawnMode.Swarm ? "swarm" : "solo", Blank(model), Blank(effort), Blank(name), Blank(project));
        AgentRouter.ConnectedMachine target;
        try
        {
            // Everything that needs no machine round trip is refused privately before anything is posted.
            AgentSpawner.Validate(request);
            if (Blank(prompt) is { } text && text.Length > 4000) throw new SpawnException("invalid_request");
            target = spawner.ResolveMachine(user, machine);
        }
        catch (SpawnException error)
        {
            await RespondAsync(InteractionCallback.Message(Private(Failure(error))));
            return;
        }

        // A quiet public placeholder: the result replaces it, or a private error does.
        await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
        {
            Content = $"Starting a `{request.Harness}` agent on `{Clean(target.MachineName)}` in `{Clean(request.Path)}`…",
            Flags = MessageFlags.SuppressNotifications,
            AllowedMentions = AllowedMentionsProperties.None
        }));

        SpawnOutcome outcome;
        try { outcome = await spawner.SpawnAsync(user, target, request); }
        catch (SpawnException error)
        {
            await DeleteResponseAsync();
            await FollowupAsync(Private(Failure(error)));
            return;
        }

        string defaultLine;
        try
        {
            defaultLine = @default switch
            {
                SpawnDefault.Here => await SetDefault(WorkerScope.Here, "for this channel"),
                SpawnDefault.Everywhere => await SetDefault(WorkerScope.Everywhere, "everywhere"),
                _ => "Default worker: unchanged."
            };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Could not save the /spawn default worker ({ErrorType}).", error.GetType().Name);
            defaultLine = "Default worker: **not saved** (database error); use `/setup-worker set`.";
        }

        var summary = Summary(outcome, request.Path) + "\n" + defaultLine;
        var receipt = await ModifyResponseAsync(message =>
        {
            message.Content = summary + (Blank(prompt) is null ? "" : "\nSending the first prompt…");
            message.Embeds = Blank(prompt) is { } first ? [AgentMessagePresentation.PromptReceipt(outcome.Name, first)] : [];
            message.AllowedMentions = AllowedMentionsProperties.None;
        });
        if (Blank(prompt) is not { } initial) return;

        // The same delivery path as /agent: AgentRouter rechecks access and its sink posts the result
        // as a reply to this message, with the attribution footer.
        string status;
        try
        {
            var result = await agents.SubmitAsync(new(user, Context.Channel.Id, PromptMessageId: receipt.Id),
                new(outcome.SessionId, initial));
            status = result.Status == "queued"
                ? $"First prompt queued. Request `{result.RequestId}`. The result will be posted in this channel."
                : $"First prompt, request `{result.RequestId}`: " + AgentMessagePresentation.ResultText(
                    new(result.RequestId, outcome.SessionId, result.Status, Error: result.Error));
        }
        catch (AgentRequestException error) { status = $"Could not confirm delivery of the first prompt: {error.Message}"; }
        await ModifyResponseAsync(message =>
        {
            message.Content = summary + "\n" + status;
            message.AllowedMentions = AllowedMentionsProperties.None;
        });

        async Task<string> SetDefault(WorkerScope scope, string where)
        {
            await defaults.SetAsync(user, Context.Channel.Id, scope, outcome.SessionId);
            return $"Default worker {where}: **yes**.";
        }
    }

    /// <summary>"Started **name** (t3 · model · machine) in `path` · Solo · MCP …".</summary>
    public static string Summary(SpawnOutcome outcome, string path)
    {
        var model = SessionAutocompleteChoices.ModelLabel(outcome.Model) ?? "default model";
        var mcp = outcome.McpReady ? "MCP: ready."
            : outcome.McpState == "verify_in_thread"
                ? "MCP: not verified yet (the agent was asked to call `swarm_status`; T3 needs the `swarm-t3` MCP server)."
                : $"MCP: **not ready** (`{Clean(outcome.McpError ?? outcome.McpState)}`); prompts still work.";
        return $"Started **{Clean(outcome.Name)}** (`{outcome.Harness}` · `{Clean(model)}` · `{Clean(outcome.Machine.MachineName)}`) " +
            $"in `{Clean(path.Trim())}`. Mode: {(outcome.Mode == "swarm" ? "Swarm" : "Solo")}, project `{Clean(outcome.ProjectId)}`. {mcp}";
    }

    public static string Failure(SpawnException error) => error.Started
        ? $"A conversation was started on your machine, but Swarm couldn't connect it: {AgentSpawner.Explain(error.Message)} " +
          $"(`{Code(error.Message)}`). Check it locally."
        : $"Not started: {AgentSpawner.Explain(error.Message)} (`{Code(error.Message)}`)";

    private static string Code(string message) => Clean(message.Split(':', 2)[0]);

    private static InteractionMessageProperties Private(string content) => new()
    {
        Content = content,
        Flags = MessageFlags.Ephemeral,
        AllowedMentions = AllowedMentionsProperties.None
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Clean(string value) => value.Replace("`", "'");
}

/// <summary>The caller's own connected machines. Nobody else's machine is ever offered.</summary>
public sealed class SpawnMachineAutocomplete(AgentRouter agents) : IAutocompleteProvider<AutocompleteInteractionContext>
{
    public ValueTask<IEnumerable<ApplicationCommandOptionChoiceProperties>?> GetChoicesAsync(
        ApplicationCommandInteractionDataOption option, AutocompleteInteractionContext context)
    {
        var machines = agents.Machines(context.User.Id.ToString());
        var duplicates = machines.GroupBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<ApplicationCommandOptionChoiceProperties> choices = machines
            .Select(x => (x.MachineId, Label: duplicates.Contains(x.MachineName)
                ? $"{x.MachineName} · #{x.MachineId[..Math.Min(6, x.MachineId.Length)]}" : x.MachineName))
            .Where(x => x.Label.Contains(option.Value ?? "", StringComparison.OrdinalIgnoreCase))
            .Take(25)
            .Select(x => new ApplicationCommandOptionChoiceProperties(x.Label[..Math.Min(100, x.Label.Length)], x.MachineId))
            .ToArray();
        return new(choices);
    }
}

/// <summary>Model and effort choices for the selected harness and machine, from that machine's Codex.</summary>
public abstract class SpawnOptionsAutocomplete(AgentSpawner spawner) : IAutocompleteProvider<AutocompleteInteractionContext>
{
    protected abstract IEnumerable<string> Options(IReadOnlyList<(string Id, string[] Reasoning)> models,
        string harness, string? model);

    public async ValueTask<IEnumerable<ApplicationCommandOptionChoiceProperties>?> GetChoicesAsync(
        ApplicationCommandInteractionDataOption option, AutocompleteInteractionContext context)
    {
        var options = context.Interaction.Data.Options;
        var harness = Harness(options.FirstOrDefault(x => x.Name == "harness")?.Value);
        if (harness is null) return [];
        var model = options.FirstOrDefault(x => x.Name == "model")?.Value;
        IReadOnlyList<(string, string[])> models = [];
        if (harness == "codex")
        {
            try
            {
                var machine = spawner.ResolveMachine(context.User.Id.ToString(),
                    options.FirstOrDefault(x => x.Name == "machine")?.Value);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                models = await spawner.ModelsAsync(context.User.Id.ToString(), machine, harness, timeout.Token);
            }
            catch (SpawnException) { return []; }
            catch (OperationCanceledException) { return []; }
        }
        return Options(models, harness, string.IsNullOrWhiteSpace(model) ? null : model)
            .Where(x => x.Contains(option.Value ?? "", StringComparison.OrdinalIgnoreCase))
            .Where(x => x.Length is > 0 and <= 100).Distinct().Take(25)
            .Select(x => new ApplicationCommandOptionChoiceProperties(x, x)).ToArray();
    }

    /// <summary>The harness option as Discord sends it: the choice's enum value or name.</summary>
    public static string? Harness(string? value) =>
        Enum.TryParse<SpawnHarness>(value, ignoreCase: true, out var harness) && Enum.IsDefined(harness)
            ? harness == SpawnHarness.T3 ? "t3" : "codex"
            : null;
}

public sealed class SpawnModelAutocomplete(AgentSpawner spawner) : SpawnOptionsAutocomplete(spawner)
{
    // T3 has no model catalog command: the model is typed (for example claude-opus-5-5 or gpt-5.5).
    protected override IEnumerable<string> Options(IReadOnlyList<(string Id, string[] Reasoning)> models,
        string harness, string? model) => models.Select(m => m.Id);
}

public sealed class SpawnEffortAutocomplete(AgentSpawner spawner) : SpawnOptionsAutocomplete(spawner)
{
    private static readonly string[] Common = ["low", "medium", "high", "xhigh"];

    protected override IEnumerable<string> Options(IReadOnlyList<(string Id, string[] Reasoning)> models,
        string harness, string? model) => harness == "t3"
        ? Common
        : models.Where(m => model is null || m.Id == model).SelectMany(m => m.Reasoning);
}
