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
    string? Name = null, RegisteredSession? Session = null, SessionAccess? Access = null)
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
            "accepts your prompts. " + SwarmReason + "Change it with `/setup-worker set`." + FallthroughNote,
        _ => ""
    };

    // Swarm refusals name the project and why (not a member / project not set up); Solo stays generic.
    private string SwarmReason => Access?.Result is SessionAccessResult.NotProjectMember or SessionAccessResult.ProjectNotSetUp
        ? Access.Explanation + " "
        : "";

    private string ScopeLabel => Scope == WorkerScope.Here ? "(set for this channel)" : "(set for everywhere)";

    // A channel default deliberately never falls through to the personal one.
    private string FallthroughNote => Scope == WorkerScope.Here
        ? " Your personal default is not used while this channel has its own; " +
          "`/setup-worker clear scope:here` removes it."
        : "";
}

/// <summary>
/// One row of <c>/workers</c>. <see cref="Visible"/> is false for a default that points at a session the viewer
/// could not prompt; such rows carry no session details and are not shown.
/// </summary>
public sealed record WorkerListing(string UserId, WorkerScope Scope, bool Visible, string? SessionName = null,
    string? Model = null, string? MachineName = null, string? Harness = null, bool Online = false);

/// <summary>Stores and resolves the per-user default sessions behind <c>@swarm</c> mentions.</summary>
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
        // Same server-side Solo/Swarm decision as /agent; AgentRouter rechecks it on delivery.
        var access = await registry.CheckAccessAsync(userId, entry.SessionId, ct);
        if (access.Allowed) return new(WorkerResolutionStatus.Ready, scope, access.Session!.Name, access.Session);
        return new(registry.IsRegistered(entry.SessionId) ? WorkerResolutionStatus.NotAllowed : WorkerResolutionStatus.Offline,
            scope, entry.SessionName, Access: access);
    }

    /// <summary>
    /// Who has which default in this channel/thread, plus the viewer's own personal default. A row is visible when
    /// it is the viewer's own default or the viewer could prompt its session (the same Solo/Swarm rule as
    /// <c>/agent</c>, applied to the stored session while it is offline); other rows are returned without details.
    /// </summary>
    public async Task<IReadOnlyList<WorkerListing>> ListAsync(string viewerId, ulong channelId, CancellationToken ct = default)
    {
        var listings = new List<WorkerListing>();
        foreach (var row in await data.ListChannelAsync(channelId.ToString(), viewerId, ct))
        {
            var scope = row.ChannelId is null ? WorkerScope.Everywhere : WorkerScope.Here;
            var live = registry.Find(row.SessionId);
            var session = live ?? new RegisteredSession(row.SessionId, Guid.Empty,
                new(row.OwnerId, row.MachineKey, row.MachineName), row.SessionName, row.ProjectId, row.Harness,
                row.Mode, default, row.Control);
            bool visible = row.UserId == viewerId || await registry.CouldPromptAsync(viewerId, session, ct);
            listings.Add(visible
                ? new(row.UserId, scope, true, session.Name, session.Model, session.Identity.MachineName,
                    session.Harness, live is not null)
                : new(row.UserId, scope, false));
        }
        return listings;
    }

    /// <summary>"online", "offline" or "not available to you" for <c>/setup-worker show</c>.</summary>
    public async Task<string> DescribeAsync(string userId, WorkerDefaultEntry entry, CancellationToken ct = default) =>
        await registry.FindAvailableAsync(userId, entry.SessionId, ct) is not null ? "online"
        : registry.IsRegistered(entry.SessionId) ? "connected, but not available to you" : "offline";

    public static string Safe(string? name) => (name ?? "").Replace("`", "'");

    private static string? ChannelKey(ulong channelId, WorkerScope scope) =>
        scope == WorkerScope.Here ? channelId.ToString() : null;
}
