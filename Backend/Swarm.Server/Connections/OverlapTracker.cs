using System.Text;
using System.Text.Json;
using Swarm.Server.Classi;
using Swarm.Server.Db.Repositories;

namespace Swarm.Server.Connections;

/// <summary>
/// The <c>session.activity</c> payload: where a Swarm-mode session's workspace stands in git. A null
/// <see cref="Repo"/> withdraws the session's snapshot (not a repository, or the session switched to Solo).
/// </summary>
public sealed record ActivityReport(Guid SessionId, string? Repo = null, string? Branch = null,
    string[]? Files = null, bool Truncated = false);

/// <summary>Another teammate's agent changing some of the same files, as one session sees it.</summary>
public sealed record SessionOverlap(Guid SessionId, string Name, string OwnerId, string Harness,
    string MachineName, string? Branch, string? OwnBranch, string Repo, string[] Files, int FileCount);

public sealed record OverlapSide(Guid SessionId, string Name, string OwnerId, string Harness, string? Branch);

/// <summary>One quiet #agents post: both agents, the shared files, and which of them are new since the last post.</summary>
public sealed record OverlapWarning(string ProjectKey, string Repo, OverlapSide First, OverlapSide Second,
    string[] Files, string[] NewFiles);

/// <summary>Delivery for <see cref="OverlapTracker"/>. Both calls must return quickly (queue, don't send inline).</summary>
public interface IOverlapPublisher
{
    /// <summary>Posts the warning to the project's #agents channel.</summary>
    ValueTask WarnAsync(OverlapWarning warning);
    /// <summary>Sends a session's current overlaps to its connector as <c>session.overlaps</c>.</summary>
    ValueTask PushAsync(Guid connectionId, Guid sessionId, IReadOnlyList<SessionOverlap> overlaps);
}

/// <summary>
/// Overlap warning: connectors report the branch and changed files of each Swarm-mode session; when two
/// teammates' agents change the same files of the same repository, both hear about it before anyone pushes.
/// Snapshots live only in memory and only while the session is connected and in Swarm mode.
/// <para>
/// A pair is compared only when both sessions are connected in Swarm mode, carry the same project key and
/// repository identity, belong to different people, and both people are active members of that provisioned
/// project. Branches don't matter: the same file changed on two branches still conflicts at merge time.
/// One warning is posted per pair; another only when new files join the overlap; an overlap that clears
/// starts over.
/// </para>
/// </summary>
public sealed class OverlapTracker(SessionRegistry registry, SessionRepository data, IOverlapPublisher publisher)
{
    public const int MaxFiles = 500, MaxPathLength = 1024, MaxRepoLength = 300, MaxBranchLength = 255;
    /// <summary>Files listed per overlap in swarm_status; the count is always complete.</summary>
    public const int ListedFiles = 50;

    private sealed record Snapshot(Guid ConnectionId, string Repo, string? Branch, HashSet<string> Files);

    private sealed class Pair
    {
        public HashSet<string> Current = new(StringComparer.Ordinal);
        /// <summary>Every file already announced since the overlap last cleared.</summary>
        public readonly HashSet<string> Warned = new(StringComparer.Ordinal);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Snapshot> _snapshots = new();
    private readonly Dictionary<(Guid, Guid), Pair> _pairs = new();

    /// <summary>
    /// Records a report and returns the reporting session's current overlaps, or null when the session is not
    /// registered on this connection. Solo sessions are never compared: their report only clears old state.
    /// </summary>
    public async Task<IReadOnlyList<SessionOverlap>?> ReportAsync(Guid connectionId, ActivityReport report,
        CancellationToken ct = default)
    {
        Validate(report);
        if (registry.FindConnected(connectionId, report.SessionId) is not { } session) return null;
        var warnings = new List<OverlapWarning>();
        var pushes = new List<(Guid Connection, Guid Session, IReadOnlyList<SessionOverlap> Overlaps)>();
        IReadOnlyList<SessionOverlap> own;
        await _gate.WaitAsync(ct);
        try
        {
            var affected = new HashSet<Guid>();
            if (session.Mode != "swarm" || report.Repo is null)
            {
                Remove(session.SessionId, affected);
            }
            else
            {
                var files = new HashSet<string>(report.Files ?? [], StringComparer.Ordinal);
                var mine = new Snapshot(connectionId, report.Repo, report.Branch, files);
                _snapshots[session.SessionId] = mine;
                foreach (var (otherId, other) in _snapshots.ToArray())
                {
                    if (otherId == session.SessionId) continue;
                    if (Live(otherId, other) is not { } partner) { Remove(otherId, affected); continue; }
                    var key = Key(session.SessionId, otherId);
                    var overlap = new HashSet<string>(StringComparer.Ordinal);
                    if (other.Repo == mine.Repo && partner.ProjectId == session.ProjectId &&
                        partner.Identity.OwnerId != session.Identity.OwnerId)
                    {
                        overlap.UnionWith(files);
                        overlap.IntersectWith(other.Files);
                        if (overlap.Count > 0 && !await TeammatesAsync(session, partner, ct)) overlap.Clear();
                    }
                    if (overlap.Count == 0)
                    {
                        if (_pairs.Remove(key)) affected.Add(otherId);
                        continue;
                    }
                    if (!_pairs.TryGetValue(key, out var pair)) _pairs[key] = pair = new();
                    if (!pair.Current.SetEquals(overlap)) affected.Add(otherId);
                    pair.Current = overlap;
                    var fresh = overlap.Where(file => !pair.Warned.Contains(file)).Order(StringComparer.Ordinal).ToArray();
                    if (fresh.Length == 0) continue;
                    pair.Warned.UnionWith(overlap);
                    warnings.Add(new(session.ProjectId, mine.Repo,
                        Side(session, mine), Side(partner, other),
                        overlap.Order(StringComparer.Ordinal).ToArray(), fresh));
                }
            }
            affected.Remove(session.SessionId);
            foreach (var id in affected)
                if (_snapshots.TryGetValue(id, out var snapshot))
                    pushes.Add((snapshot.ConnectionId, id, Overlaps(id)));
            own = _snapshots.ContainsKey(session.SessionId) ? Overlaps(session.SessionId) : [];
        }
        finally { _gate.Release(); }

        foreach (var warning in warnings) await publisher.WarnAsync(warning);
        foreach (var (connection, id, overlaps) in pushes) await publisher.PushAsync(connection, id, overlaps);
        return own;
    }

    /// <summary>Drops one session's snapshot (unregistered, disconnected from Discord, or now Solo).</summary>
    public Task ForgetAsync(Guid sessionId) => ForgetWhereAsync(id => id == sessionId);

    /// <summary>Drops every snapshot reported over a connection that closed.</summary>
    public Task DisconnectAsync(Guid connectionId) => ForgetWhereAsync(id => _snapshots[id].ConnectionId == connectionId);

    /// <summary>The session's current overlaps, for tests and diagnostics.</summary>
    public async Task<IReadOnlyList<SessionOverlap>> CurrentAsync(Guid sessionId)
    {
        await _gate.WaitAsync();
        try { return _snapshots.ContainsKey(sessionId) ? Overlaps(sessionId) : []; }
        finally { _gate.Release(); }
    }

    private async Task ForgetWhereAsync(Func<Guid, bool> match)
    {
        var pushes = new List<(Guid Connection, Guid Session, IReadOnlyList<SessionOverlap> Overlaps)>();
        await _gate.WaitAsync();
        try
        {
            var affected = new HashSet<Guid>();
            foreach (var id in _snapshots.Keys.Where(match).ToArray()) Remove(id, affected);
            foreach (var id in affected)
                if (_snapshots.TryGetValue(id, out var snapshot))
                    pushes.Add((snapshot.ConnectionId, id, Overlaps(id)));
        }
        finally { _gate.Release(); }
        foreach (var (connection, id, overlaps) in pushes) await publisher.PushAsync(connection, id, overlaps);
    }

    /// <summary>Removes a snapshot and its pairs; partners that lost an overlap are added to <paramref name="affected"/>.</summary>
    private void Remove(Guid sessionId, HashSet<Guid> affected)
    {
        _snapshots.Remove(sessionId);
        foreach (var key in _pairs.Keys.Where(k => k.Item1 == sessionId || k.Item2 == sessionId).ToArray())
        {
            _pairs.Remove(key);
            affected.Add(key.Item1 == sessionId ? key.Item2 : key.Item1);
        }
    }

    /// <summary>The live registration behind a snapshot, while it is still connected in Swarm mode.</summary>
    private RegisteredSession? Live(Guid sessionId, Snapshot snapshot) =>
        registry.FindConnected(snapshot.ConnectionId, sessionId) is { Mode: "swarm" } session ? session : null;

    private IReadOnlyList<SessionOverlap> Overlaps(Guid sessionId)
    {
        var mine = _snapshots[sessionId];
        var result = new List<SessionOverlap>();
        foreach (var (key, pair) in _pairs)
        {
            if (key.Item1 != sessionId && key.Item2 != sessionId) continue;
            var otherId = key.Item1 == sessionId ? key.Item2 : key.Item1;
            if (!_snapshots.TryGetValue(otherId, out var other) || Live(otherId, other) is not { } partner) continue;
            var files = pair.Current.Order(StringComparer.Ordinal).ToArray();
            result.Add(new(otherId, partner.Name, partner.Identity.OwnerId, partner.Harness,
                partner.Identity.MachineName, other.Branch, mine.Branch, other.Repo,
                files.Take(ListedFiles).ToArray(), files.Length));
        }
        return result.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Both people are active members of the provisioned project both sessions name.</summary>
    private async Task<bool> TeammatesAsync(RegisteredSession a, RegisteredSession b, CancellationToken ct) =>
        await data.GetSwarmProjectAccessAsync(a.ProjectId, a.Identity.OwnerId, b.Identity.OwnerId, ct)
            is { CallerIsMember: true };

    private static OverlapSide Side(RegisteredSession session, Snapshot snapshot) =>
        new(session.SessionId, session.Name, session.Identity.OwnerId, session.Harness, snapshot.Branch);

    private static (Guid, Guid) Key(Guid a, Guid b) => a.CompareTo(b) < 0 ? (a, b) : (b, a);

    private static void Validate(ActivityReport report)
    {
        static bool Text(string? value, int max) =>
            value is { Length: > 0 } && value.Length <= max && !value.Any(char.IsControl);
        if (report.SessionId == Guid.Empty ||
            (report.Repo is not null && !Text(report.Repo, MaxRepoLength)) ||
            (report.Branch is not null && !Text(report.Branch, MaxBranchLength)) ||
            report.Files is { Length: > MaxFiles } ||
            (report.Files?.Any(file => !Text(file, MaxPathLength)) ?? false))
            throw new JsonException("Invalid activity report");
    }
}

/// <summary>Text of the quiet #agents post. Mentions render names but ping nobody (mentions are disabled).</summary>
public static class OverlapMessages
{
    private const int MaxLength = 1900;

    public static string Warning(OverlapWarning warning)
    {
        var text = new StringBuilder();
        text.Append($"⚠️ **Overlapping changes** in `{Clean(warning.Repo)}`\n");
        text.Append($"{Agent(warning.First)} and {Agent(warning.Second)} are both changing ");
        text.Append(warning.Files.Length == 1 ? "1 file" : $"{warning.Files.Length} files");
        text.Append(warning.NewFiles.Length < warning.Files.Length
            ? $" ({warning.NewFiles.Length} new since the last warning):\n" : ":\n");
        // New files first, so a repeat warning leads with what changed.
        var ordered = warning.NewFiles.Concat(warning.Files.Except(warning.NewFiles, StringComparer.Ordinal)).ToArray();
        const string closing = "\nCoordinate before either of you pushes. Both agents see this in `swarm_status` (`overlaps`).";
        int listed = 0;
        foreach (var file in ordered)
        {
            string item = (listed == 0 ? "" : ", ") + $"`{Clean(file)}`";
            int remaining = ordered.Length - listed - 1;
            if (text.Length + item.Length + closing.Length + (remaining > 0 ? 24 : 0) > MaxLength) break;
            text.Append(item);
            listed++;
        }
        if (listed < ordered.Length) text.Append($"{(listed == 0 ? "" : " ")}… and {ordered.Length - listed} more");
        text.Append(closing);
        return text.ToString();
    }

    private static string Agent(OverlapSide side) =>
        $"**{Clean(side.Name)}** (<@{side.OwnerId}>, {side.Harness}, " +
        (side.Branch is null ? "unknown branch)" : $"branch `{Clean(side.Branch)}`)");

    private static string Clean(string value)
    {
        value = value.Replace('`', '\'').Replace("*", "").Replace("\n", " ");
        return value.Length <= 200 ? value : value[..199] + "…";
    }
}
