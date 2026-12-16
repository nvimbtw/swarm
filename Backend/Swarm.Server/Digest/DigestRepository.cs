using Microsoft.Data.Sqlite;
using Swarm.Server.Db;

namespace Swarm.Server.Digest;

/// <summary>
/// Reads a project's agent activity for a digest window and remembers which day's digest was posted.
/// A request belongs to a project through its target session's project; a handoff through its requesting
/// session's project; a Jira touch through the project whose Jira it changed.
/// </summary>
public sealed class DigestRepository(DatabaseService database)
{
    public async Task<IReadOnlyList<DigestProject>> ProjectsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await ReadProjectsAsync(connection, "1=1", ct);
    }

    public async Task<DigestProject?> ProjectAsync(long projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return (await ReadProjectsAsync(connection, "p.ID=$id", ct, ("$id", projectId))).SingleOrDefault();
    }

    /// <summary>
    /// Projects in <paramref name="guildId"/> that own one of <paramref name="discordIds"/>: as a saved project
    /// channel (Channel rows, e.g. #jira or #agents) or as the project's Discord category.
    /// </summary>
    public async Task<IReadOnlyList<DigestProject>> ProjectsForChannelsAsync(ulong guildId,
        IReadOnlyCollection<ulong> discordIds, CancellationToken ct)
    {
        if (discordIds.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        var names = discordIds.Select((_, index) => "$c" + index).ToList();
        string list = string.Join(", ", names);
        var parameters = discordIds.Select((id, index) => (names[index], (object?)id.ToString()))
            .Append(("$guild", guildId.ToString())).ToArray();
        return await ReadProjectsAsync(connection, $"""
            s.DiscordGuildID=$guild AND (p.DiscordCategoryID IN ({list}) OR EXISTS(
                SELECT 1 FROM Channel c WHERE c.ProjectID=p.ID AND c.DiscordChannelID IN ({list})))
            """, ct, parameters);
    }

    public async Task<bool> IsActiveMemberAsync(long serverId, ulong userId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = Command(connection, """
            SELECT COUNT(*) FROM Member m JOIN "User" u ON u.ID=m.UserID
            WHERE m.ServerID=$server AND u.DiscordUserID=$user AND m.LeftAt IS NULL;
            """, ("$server", serverId), ("$user", userId.ToString()));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<DigestReport> ReadAsync(DigestProject project, DateOnly date, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var window = new (string, object?)[]
        {
            ("$project", project.Id), ("$from", Stamp(from)), ("$to", Stamp(to))
        };

        var received = new List<DigestRequest>();
        var handoffs = new List<DigestRequest>();
        using (var command = Command(connection, """
            SELECT w.ID, w.TargetSessionID, w.RequesterSessionID, w.Kind, w.Status, w.Prompt, w.Model,
                   w.DiscordChannelID, w.CreatedAt,
                   COALESCE(t.WorkspaceProjectID=$project, 0), COALESCE(r.WorkspaceProjectID=$project, 0)
            FROM WorkRequest w
            LEFT JOIN Session t ON t.ID=w.TargetSessionID
            LEFT JOIN Session r ON r.ID=w.RequesterSessionID
            WHERE w.CreatedAt >= $from AND w.CreatedAt < $to AND w.Kind IN ('agent.submit', 'agent.delegate')
              AND (t.WorkspaceProjectID=$project OR (w.Kind='agent.delegate' AND r.WorkspaceProjectID=$project))
            ORDER BY w.CreatedAt, w.ID;
            """, window))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var request = new DigestRequest(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                    reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader[6] as string, reader[7] as string,
                    reader.GetString(8));
                if (reader.GetInt64(9) == 1) received.Add(request);
                if (reader.GetInt64(10) == 1 && request.FromAgent) handoffs.Add(request);
            }
        }

        var touches = new List<DigestTouch>();
        using (var command = Command(connection, """
            SELECT SessionID, JiraIssueKey, Summary, URL, Action, CreatedAt FROM IssueTouch
            WHERE ProjectID=$project AND CreatedAt >= $from AND CreatedAt < $to
            ORDER BY CreatedAt, ID;
            """, window))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                touches.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader[3] as string, reader.GetString(4), reader.GetString(5)));
        }

        var ids = received.SelectMany(r => new[] { r.TargetSessionId, r.RequesterSessionId ?? Guid.Empty })
            .Concat(handoffs.SelectMany(r => new[] { r.TargetSessionId, r.RequesterSessionId!.Value }))
            .Concat(touches.Select(t => t.SessionId))
            .Where(id => id != Guid.Empty).ToHashSet();
        var agents = await ReadAgentsAsync(connection, ids, ct);

        // Sections in order of first activity, so the digest reads like the day did.
        var order = new List<Guid>();
        void Saw(Guid id) { if (!order.Contains(id)) order.Add(id); }
        foreach (var (time, id) in received.Select(r => (r.CreatedAt, r.TargetSessionId))
                     .Concat(handoffs.Select(r => (r.CreatedAt, r.RequesterSessionId!.Value)))
                     .Concat(touches.Select(t => (t.CreatedAt, t.SessionId)))
                     .OrderBy(x => x.Item1, StringComparer.Ordinal))
            Saw(id);

        var sections = order.Where(agents.ContainsKey).Select(id => new DigestSection(agents[id],
            received.Where(r => r.TargetSessionId == id).ToList(),
            handoffs.Where(r => r.RequesterSessionId == id).ToList(),
            touches.Where(t => t.SessionId == id).ToList())).ToList();
        return new DigestReport(project, date, from, to, sections, agents);
    }

    /// <summary>The last day whose digest was posted for the project, if any.</summary>
    public async Task<DateOnly?> LastPostedAsync(long projectId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = Command(connection, "SELECT LastDigestDate FROM ProjectDigest WHERE ProjectID=$project;",
            ("$project", projectId));
        return await command.ExecuteScalarAsync(ct) is string value && DateOnly.TryParseExact(value, "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
            ? date : null;
    }

    /// <summary>
    /// Atomically records that <paramref name="date"/>'s digest is being posted. False when it (or a later one)
    /// already was, so two runs, or a restart, never post the same day twice. Returns the previous date so a
    /// post that fails before anything reached Discord can be released.
    /// </summary>
    public async Task<(bool Claimed, string? Previous)> ClaimAsync(long projectId, DateOnly date, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        using var read = Command(connection, "SELECT LastDigestDate FROM ProjectDigest WHERE ProjectID=$project;",
            ("$project", projectId));
        read.Transaction = transaction;
        string? previous = await read.ExecuteScalarAsync(ct) as string;
        using var claim = Command(connection, """
            INSERT INTO ProjectDigest (ProjectID, LastDigestDate, PostedAt) VALUES ($project, $date, $now)
            ON CONFLICT(ProjectID) DO UPDATE SET LastDigestDate=excluded.LastDigestDate,
                PostedAt=excluded.PostedAt, DiscordMessageID=NULL
            WHERE ProjectDigest.LastDigestDate < excluded.LastDigestDate;
            """, ("$project", projectId), ("$date", DateText(date)), ("$now", Stamp(now)));
        claim.Transaction = transaction;
        bool claimed = await claim.ExecuteNonQueryAsync(ct) == 1;
        transaction.Commit();
        return (claimed, previous);
    }

    public async Task CompleteAsync(long projectId, ulong messageId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await DatabaseQueries.ExecuteAsync(connection, null,
            "UPDATE ProjectDigest SET DiscordMessageID=$message WHERE ProjectID=$project;", ct,
            ("$message", messageId.ToString()), ("$project", projectId));
    }

    public async Task ReleaseAsync(long projectId, DateOnly date, string? previous, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await DatabaseQueries.ExecuteAsync(connection, null, previous is null
                ? "DELETE FROM ProjectDigest WHERE ProjectID=$project AND LastDigestDate=$date;"
                : "UPDATE ProjectDigest SET LastDigestDate=$previous, DiscordMessageID=NULL WHERE ProjectID=$project AND LastDigestDate=$date;",
            ct, ("$project", projectId), ("$date", DateText(date)), ("$previous", previous));
    }

    private static async Task<Dictionary<Guid, DigestAgent>> ReadAgentsAsync(SqliteConnection connection,
        IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var agents = new Dictionary<Guid, DigestAgent>();
        // SQLite allows at least 999 parameters; one digest never names that many sessions, but stay safe.
        foreach (var chunk in ids.Chunk(500))
        {
            var names = chunk.Select((_, index) => "$s" + index).ToList();
            using var command = Command(connection, $"""
                SELECT s.ID, s.SessionName, COALESCE(h.Name, ''), u.DiscordUserID, m.DisplayName
                FROM Session s
                JOIN "User" u ON u.ID=s.OwnerUserID
                LEFT JOIN Harness h ON h.ID=s.HarnessID
                LEFT JOIN Member m ON m.ID=s.OwnerMemberID
                WHERE s.ID IN ({string.Join(", ", names)});
                """, chunk.Select((id, index) => (names[index], (object?)id.ToString())).ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = Guid.Parse(reader.GetString(0));
                agents[id] = new DigestAgent(id, reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader[4] as string);
            }
        }
        return agents;
    }

    private static async Task<IReadOnlyList<DigestProject>> ReadProjectsAsync(SqliteConnection connection,
        string where, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, $"""
            SELECT p.ID, p.Key, p.Name, p.ServerID, s.DiscordGuildID
            FROM Project p JOIN Server s ON s.ID=p.ServerID
            WHERE {where} ORDER BY p.ID;
            """, parameters);
        var projects = new List<DigestProject>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            projects.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetString(4)));
        return projects;
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return connection;
    }

    /// <summary>The same round-trip UTC format every CreatedAt column uses, so text comparison orders by time.</summary>
    internal static string Stamp(DateTimeOffset instant) => instant.ToUniversalTime().ToString("O");

    internal static string DateText(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
