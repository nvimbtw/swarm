using Swarm.Server.Classi;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public static class SessionAutocompleteChoices
{
    public const int MaxChoiceLength = 100; // Discord's limit for an autocomplete choice name.

    // "claude-opus-5-5" → "opus-5.5", "claude-sonnet-4-5-20250929" → "sonnet-4.5"; others stay as reported.
    public static string? ModelLabel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var label = model.Trim();
        if (label.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            label = Regex.Replace(label["claude-".Length..], @"-\d{8}$", "");
            label = Regex.Replace(label, @"-(\d+)-(\d+)$", "-$1.$2");
        }
        return label;
    }

    // "Swarm-t3 · opus-5.5 · laptop": the session's name, the conversation's model (or its harness
    // when the harness does not report one) and the machine. The name absorbs any truncation.
    public static string Label(RegisteredSession session, string? suffix = null)
    {
        var tail = $" · {Clip(ModelLabel(session.Model) ?? session.Harness, 30)} · {Clip(session.Identity.MachineName, 24)}";
        if (suffix is not null) tail += " · " + suffix;
        return Clip(session.Name, MaxChoiceLength - tail.Length) + tail;
    }

    public static IReadOnlyList<(RegisteredSession Session, string Label)> Labelled(IEnumerable<RegisteredSession> sessions)
    {
        var ordered = sessions.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.SessionId).ToArray();
        var duplicates = ordered.GroupBy(s => Label(s), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Two conversations can share name, model and machine; a short ID keeps every choice distinct.
        return ordered.Select(s => (s, duplicates.Contains(Label(s)) ? Label(s, "#" + s.SessionId.ToString()[..6]) : Label(s)))
            .ToArray();
    }

    public static IEnumerable<ApplicationCommandOptionChoiceProperties> FromSessions(
        IEnumerable<RegisteredSession> sessions, string? query) =>
        Labelled(sessions)
            .Where(s => s.Label.Contains(query ?? "", StringComparison.OrdinalIgnoreCase))
            .Take(25)
            .Select(s => new ApplicationCommandOptionChoiceProperties(s.Label, s.Session.SessionId.ToString()));

    // Discord submits the typed text when no choice was picked (for example when the autocomplete
    // list had not loaded yet). Accept it only when it names exactly one of the offered sessions.
    public static RegisteredSession? Resolve(IEnumerable<RegisteredSession> sessions, string input)
    {
        var labelled = Labelled(sessions);
        if (Guid.TryParse(input, out var id)) return labelled.FirstOrDefault(s => s.Session.SessionId == id).Session;
        var text = input.Trim();
        var matches = labelled.Where(s => s.Label.Equals(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
            matches = labelled.Where(s => s.Session.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0].Session : null;
    }

    private static string Clip(string value, int max) =>
        value.Length <= max ? value : value[..Math.Max(0, max - 1)] + "…";
}

public sealed class AgentSessionAutocomplete(SessionRegistry registry) : IAutocompleteProvider<AutocompleteInteractionContext>
{
    // Only offer sessions the caller may prompt; the server-side check in AgentRouter stays authoritative.
    public async ValueTask<IEnumerable<ApplicationCommandOptionChoiceProperties>?> GetChoicesAsync(
        ApplicationCommandInteractionDataOption option, AutocompleteInteractionContext context) =>
        SessionAutocompleteChoices.FromSessions(await registry.AvailableAsync(context.User.Id.ToString()), option.Value);
}

public sealed class OwnedSessionAutocomplete(SessionRegistry registry) : IAutocompleteProvider<AutocompleteInteractionContext>
{
    public ValueTask<IEnumerable<ApplicationCommandOptionChoiceProperties>?> GetChoicesAsync(
        ApplicationCommandInteractionDataOption option, AutocompleteInteractionContext context) =>
        new(SessionAutocompleteChoices.FromSessions(registry.List(context.User.Id.ToString()), option.Value));
}

public abstract class AgentOptionsAutocomplete(AgentRouter agents, WorkerDefaults defaults) : IAutocompleteProvider<AutocompleteInteractionContext>
{
    protected abstract IEnumerable<string> Options(JsonElement data,
        IReadOnlyList<ApplicationCommandInteractionDataOption> options);

    public async ValueTask<IEnumerable<ApplicationCommandOptionChoiceProperties>?> GetChoicesAsync(
        ApplicationCommandInteractionDataOption option, AutocompleteInteractionContext context)
    {
        var options = context.Interaction.Data.Options;
        var selected = options.FirstOrDefault(x => x.Name == "session")?.Value;
        Guid sessionId;
        if (selected is not null) { if (!Guid.TryParse(selected, out sessionId)) return []; }
        else if (await defaults.ResolveAsync(context.User.Id.ToString(), context.Channel.Id) is { Session: { } worker })
            sessionId = worker.SessionId; // /work has no session option: its options describe the default worker.
        else return [];
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var data = await agents.DescribeAsync(context.User.Id.ToString(), sessionId, timeout.Token);
            if (!data.TryGetProperty("status", out var status) || status.GetString() != "available") return [];
            return Options(data, options).Where(x => x.Contains(option.Value ?? "", StringComparison.OrdinalIgnoreCase))
                .Where(x => x.Length is > 0 and <= 100).Distinct().Take(25)
                .Select(x => new ApplicationCommandOptionChoiceProperties(x, x)).ToArray();
        }
        catch (AgentRequestException) { return []; }
    }
}

public sealed class AgentModelAutocomplete(AgentRouter agents, WorkerDefaults defaults) : AgentOptionsAutocomplete(agents, defaults)
{
    protected override IEnumerable<string> Options(JsonElement data,
        IReadOnlyList<ApplicationCommandInteractionDataOption> options) =>
        data.TryGetProperty("models", out var models)
            ? models.EnumerateArray().Select(m => m.GetProperty("id").GetString()!)
            : [];
}

public sealed class AgentReasoningAutocomplete(AgentRouter agents, WorkerDefaults defaults) : AgentOptionsAutocomplete(agents, defaults)
{
    protected override IEnumerable<string> Options(JsonElement data,
        IReadOnlyList<ApplicationCommandInteractionDataOption> options)
    {
        if (!data.TryGetProperty("models", out var models) || models.GetArrayLength() == 0) return [];
        var model = options.FirstOrDefault(x => x.Name == "model")?.Value ?? data.GetProperty("model").GetString();
        return models.EnumerateArray()
            .Where(m => m.GetProperty("id").GetString() == model)
            .SelectMany(m => m.GetProperty("reasoning").EnumerateArray()).Select(r => r.GetString()!);
    }
}


public sealed class AgentDeliveryAutocomplete(AgentRouter agents, WorkerDefaults defaults) : AgentOptionsAutocomplete(agents, defaults)
{
    protected override IEnumerable<string> Options(JsonElement data,
        IReadOnlyList<ApplicationCommandInteractionDataOption> options) =>
        data.TryGetProperty("deliveryModes", out var modes)
            ? modes.EnumerateArray().Select(mode => mode.GetString()!)
            : ["queue", "inject"]; // Compatibility with older Codex connectors.
}
