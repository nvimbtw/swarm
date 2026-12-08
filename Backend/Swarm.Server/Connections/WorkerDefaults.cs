using Swarm.Server.Classi;
using Swarm.Server.Db.Repositories;

namespace Swarm.Server.Connections;

/// <summary><c>here</c> = the current channel or thread (a thread ID is its own channel ID); <c>everywhere</c> = personal.</summary>
public enum WorkerScope
{
    [NetCord.Services.ApplicationCommands.SlashCommandChoice(Name = "here")] Here,
    [NetCord.Services.ApplicationCommands.SlashCommandChoice(Name = "everywhere")] Everywhere
}

public enum WorkerResolutionStatus { Ready, NoDefault, Offline, NotAllowed }

public sealed record WorkerResolution(WorkerResolutionStatus Status, WorkerScope? Scope = null,
    string? Name = null, RegisteredSession? Session = null)
{
    /// <summary>Why nothing was sent, for every status except <see cref="WorkerResolutionStatus.Ready"/>.</summary>
    public string Explanation => Status switch
    {
        WorkerResolutionStatus.NoDefault =>
            "Not sent: you have no default worker here or everywhere. " +
            "Choose one with `/setup-worker set`, or use `/agent` to pick a session.",
        WorkerResolutionStatus.Offline =>
            $"Not sent: your default worker `{WorkerDefaults.Safe(Name)}` {ScopeLabel} is offline. " +
            "Reconnect it, or change it with `/setup-worker set`." + FallthroughNote,
        WorkerResolutionStatus.NotAllowed =>
            $"Not sent: your default worker `{WorkerDefaults.Safe(Name)}` {ScopeLabel} is connected but no longer " +
            "accepts your prompts. Change it with `/setup-worker set`." + FallthroughNote,
        _ => ""
    };

    private string ScopeLabel => Scope == WorkerScope.Here ? "(set for this channel)" : "(set for everywhere)";

    // A channel default deliberately never falls through to the personal one.
    private string FallthroughNote => Scope == WorkerScope.Here
        ? " Your personal default is not used while this channel has its own; " +
          "`/setup-worker clear scope:here` removes it."
        : "";
}

/// <summary>Stores and resolves the per-user default sessions behind <c>/work</c>.</summary>
public sealed class WorkerDefaults(WorkerDefaultRepository data, SessionRegistry registry)
{
    public Task SetAsync(string userId, ulong channelId, WorkerScope scope, Guid sessionId, CancellationToken ct = default) =>
        data.SetAsync(userId, ChannelKey(channelId, scope), sessionId, ct);

    public Task<bool> ClearAsync(string userId, ulong channelId, WorkerScope scope, CancellationToken ct = default) =>
        data.ClearAsync(userId, ChannelKey(channelId, scope), ct);

    public Task<(WorkerDefaultEntry? Here, WorkerDefaultEntry? Everywhere)> GetAsync(string userId, ulong channelId,
        CancellationToken ct = default) => data.GetAsync(userId, channelId.ToString(), ct);

    /// <summary>
    /// The channel/thread default wins over the personal default. Whichever applies is the only candidate:
    /// an offline or unusable default is reported, never replaced by another session.
    /// </summary>
    public async Task<WorkerResolution> ResolveAsync(string userId, ulong channelId, CancellationToken ct = default)
    {
        var (here, everywhere) = await GetAsync(userId, channelId, ct);
        var (entry, scope) = here is not null ? (here, WorkerScope.Here) : (everywhere, WorkerScope.Everywhere);
        if (entry is null) return new(WorkerResolutionStatus.NoDefault);
        var session = registry.FindAvailable(userId, entry.SessionId);
        if (session is not null) return new(WorkerResolutionStatus.Ready, scope, session.Name, session);
        return new(registry.IsRegistered(entry.SessionId) ? WorkerResolutionStatus.NotAllowed : WorkerResolutionStatus.Offline,
            scope, entry.SessionName);
    }

    /// <summary>"online", "offline" or "not available to you" for <c>/setup-worker show</c>.</summary>
    public string Describe(string userId, WorkerDefaultEntry entry) =>
        registry.FindAvailable(userId, entry.SessionId) is not null ? "online"
        : registry.IsRegistered(entry.SessionId) ? "connected, but not available to you" : "offline";

    public static string Safe(string? name) => (name ?? "").Replace("`", "'");

    private static string? ChannelKey(ulong channelId, WorkerScope scope) =>
        scope == WorkerScope.Here ? channelId.ToString() : null;
}
