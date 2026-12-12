using Swarm.Server.Classi;
using Swarm.Server.Db.Repositories;

namespace Swarm.Server.Connections;

public sealed class SessionRegistry(SessionRepository data)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, RegisteredSession> _sessions = new();

    public async Task<RegisteredSession> RegisterAsync(Guid connectionId, InstallationIdentity identity,
        SessionRegistration request, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(request.SessionId, out var existing) &&
                (existing.Identity.OwnerId != identity.OwnerId || existing.Identity.MachineId != identity.MachineId))
                throw new InvalidOperationException("Session ID is already owned by another installation.");
            if (!_sessions.ContainsKey(request.SessionId) && _sessions.Values.Count(x =>
                x.Identity.OwnerId == identity.OwnerId && x.Identity.MachineId == identity.MachineId) >= 100)
                throw new InvalidOperationException("Session limit reached.");
        }

        await data.RegisterSessionAsync(identity, request, ct);
        var session = new RegisteredSession(request.SessionId, connectionId, identity, request.Name,
            request.ProjectId, request.Harness, request.Mode, DateTimeOffset.UtcNow, request.Control, request.Model);
        lock (_gate) _sessions[request.SessionId] = session;
        return session;
    }

    public async Task<bool> RemoveAsync(Guid connectionId, Guid sessionId, CancellationToken ct = default)
    {
        bool removed;
        lock (_gate)
            removed = _sessions.TryGetValue(sessionId, out var session) &&
                session.ConnectionId == connectionId && _sessions.Remove(sessionId);
        if (removed) await data.SetSessionStateAsync(sessionId, "disconnected", ct);
        return removed;
    }

    public async Task<RegisteredSession?> RemoveOwnedAsync(string ownerId, Guid sessionId, CancellationToken ct = default)
    {
        RegisteredSession? removed = null;
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session) && session.Identity.OwnerId == ownerId)
            {
                _sessions.Remove(sessionId);
                removed = session;
            }
        }
        if (removed is not null) await data.SetSessionStateAsync(sessionId, "disconnected", ct);
        return removed;
    }

    public async Task DisconnectAsync(Guid connectionId, CancellationToken ct = default)
    {
        Guid[] ids;
        lock (_gate)
        {
            ids = _sessions.Where(x => x.Value.ConnectionId == connectionId).Select(x => x.Key).ToArray();
            foreach (var id in ids) _sessions.Remove(id);
        }
        foreach (var id in ids) await data.SetSessionStateAsync(id, "disconnected", ct);
    }

    /// <summary>Whether a session accepts Discord prompts at all (connector control + supported harness).</summary>
    public static bool IsControllable(RegisteredSession session) =>
        session.Control && session.Harness is ("codex" or "claude" or "t3");

    /// <summary>
    /// The single authorization decision for prompting a session. Solo: owner only. Swarm: the owner, plus
    /// active members of the session's project; a project that isn't set up falls back to owner only.
    /// <paramref name="project"/> is the live membership lookup (null when the project isn't set up).
    /// </summary>
    public static SessionAccess Decide(RegisteredSession session, string userId, SwarmProjectAccess? project)
    {
        if (!IsControllable(session)) return new(SessionAccessResult.Unavailable);
        if (session.Identity.OwnerId == userId) return new(SessionAccessResult.Allowed, session);
        if (session.Mode != "swarm") return new(SessionAccessResult.Unavailable);
        if (project is null) return new(SessionAccessResult.ProjectNotSetUp, session);
        return project.CallerIsMember
            ? new(SessionAccessResult.Allowed, session, project.ProjectName)
            : new(SessionAccessResult.NotProjectMember, session, project.ProjectName);
    }

    /// <summary>Authoritative server-side check used by every path that prompts or describes a session.</summary>
    public async Task<SessionAccess> CheckAccessAsync(string userId, Guid sessionId, CancellationToken ct = default)
    {
        RegisteredSession? session;
        lock (_gate) _sessions.TryGetValue(sessionId, out session);
        if (session is null || !IsControllable(session)) return new(SessionAccessResult.Unavailable);
        // Owners and Solo sessions never need the membership lookup.
        if (session.Identity.OwnerId == userId || session.Mode != "swarm") return Decide(session, userId, null);
        var project = await data.GetSwarmProjectAccessAsync(session.ProjectId, session.Identity.OwnerId, userId, ct);
        var access = Decide(session, userId, project);
        // The session may have re-registered (e.g. switched to Solo) while membership was read.
        lock (_gate)
            return _sessions.TryGetValue(sessionId, out var current) && current == session
                ? access : new(SessionAccessResult.Unavailable);
    }

    public async Task<RegisteredSession?> FindAvailableAsync(string userId, Guid sessionId, CancellationToken ct = default) =>
        (await CheckAccessAsync(userId, sessionId, ct)) is { Allowed: true } access ? access.Session : null;

    /// <summary>Sessions <paramref name="userId"/> may prompt, for pickers. Uses one membership query.</summary>
    public async Task<RegisteredSession[]> AvailableAsync(string userId, CancellationToken ct = default)
    {
        RegisteredSession[] candidates;
        lock (_gate) candidates = _sessions.Values.Where(IsControllable).ToArray();
        if (candidates.All(x => x.Identity.OwnerId == userId || x.Mode != "swarm"))
            return candidates.Where(x => x.Identity.OwnerId == userId).ToArray();
        var peers = await data.GetSwarmPeersAsync(userId, ct);
        return candidates.Where(x => x.Identity.OwnerId == userId ||
            (x.Mode == "swarm" && peers.Contains((x.ProjectId, x.Identity.OwnerId)))).ToArray();
    }

    /// <summary>
    /// Whether <paramref name="userId"/> could prompt the stored session if it were connected: the same
    /// <see cref="Decide"/> rule with live membership. For listings that include offline sessions; delivery always
    /// uses <see cref="CheckAccessAsync"/> on the live registration.
    /// </summary>
    public async Task<bool> CouldPromptAsync(string userId, RegisteredSession stored, CancellationToken ct = default)
    {
        if (!IsControllable(stored)) return false;
        if (stored.Identity.OwnerId == userId || stored.Mode != "swarm") return Decide(stored, userId, null).Allowed;
        return Decide(stored, userId,
            await data.GetSwarmProjectAccessAsync(stored.ProjectId, stored.Identity.OwnerId, userId, ct)).Allowed;
    }

    /// <summary>The live registration, whoever may use it. Callers check access before revealing it.</summary>
    public RegisteredSession? Find(Guid sessionId)
    {
        lock (_gate) return _sessions.GetValueOrDefault(sessionId);
    }

    /// <summary>Whether any connector currently registers this session, regardless of who may use it.</summary>
    public bool IsRegistered(Guid sessionId)
    {
        lock (_gate) return _sessions.ContainsKey(sessionId);
    }

    public RegisteredSession[] List(string ownerId)
    {
        lock (_gate) return _sessions.Values.Where(x => x.Identity.OwnerId == ownerId).ToArray();
    }

    public RegisteredSession? FindConnected(Guid connectionId, Guid sessionId)
    {
        lock (_gate) return _sessions.TryGetValue(sessionId, out var session) &&
            session.ConnectionId == connectionId ? session : null;
    }
}
