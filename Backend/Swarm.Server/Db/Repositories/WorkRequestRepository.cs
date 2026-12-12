
using Swarm.Server.Classi;

namespace Swarm.Server.Db.Repositories;

public sealed class WorkRequestRepository(DatabaseService database)
{
    /// <param name="channelId">The Discord channel or thread the request came from; 0 when unknown.</param>
    public async Task CreateWorkRequestAsync(Guid requestId, string requesterId,
        AgentRequest request, CancellationToken ct = default, ulong channelId = 0)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();

        long userId = await DatabaseQueries.EnsureUserAsync(connection, transaction, requesterId, ct);

        await DatabaseQueries.ExecuteAsync(connection, transaction, @"
            INSERT INTO WorkRequest (ID, TargetSessionID, RequesterUserID, RequesterSessionID, ParentRequestID,
                Kind, DeliveryMode, Prompt, Status, Model, Reasoning, CreatedAt, DiscordChannelID, RequesterMemberID)
            VALUES ($id, $session, $user, $requesterSession, $parent, $kind, $delivery, $prompt, 'sending',
                $model, $reasoning, $now, $channel,
                (SELECT m.ID FROM Member m JOIN Project p ON p.ServerID=m.ServerID
                 JOIN Session s ON s.WorkspaceProjectID=p.ID
                 WHERE s.ID=$session AND m.UserID=$user AND m.LeftAt IS NULL));",
            ct, ("$now", DateTimeOffset.UtcNow.ToString("O")),
            ("$channel", channelId == 0 ? null : channelId.ToString()),
            ("$id", requestId.ToString()), ("$session", request.SessionId.ToString()),
            ("$user", userId), ("$delivery", request.Delivery), ("$prompt", request.Prompt),
            ("$model", (object?)request.Model ?? DBNull.Value),
            ("$reasoning", (object?)request.Reasoning ?? DBNull.Value),
            ("$requesterSession", (object?)request.Requester?.SessionId.ToString() ?? DBNull.Value),
            ("$parent", (object?)request.Requester?.ParentRequestId?.ToString() ?? DBNull.Value),
            ("$kind", request.Requester is not null ? "agent." + request.Requester.Kind
                : request.Kind is { } kind ? "agent." + kind : "agent.submit"));

        transaction.Commit();
    }

    public async Task RecordRequestUpdateAsync(Guid requestId, string status, string? output = null,
        string? error = null, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();

        string now = DateTimeOffset.UtcNow.ToString("O");

        await DatabaseQueries.ExecuteAsync(connection, transaction, @"
            UPDATE WorkRequest SET Status=$status, Error=$error,
                DeliveredAt=CASE WHEN $status IN ('queued','injected') THEN COALESCE(DeliveredAt,$now) ELSE DeliveredAt END,
                StartedAt=CASE WHEN $status='started' THEN COALESCE(StartedAt,$now) ELSE StartedAt END,
                FinishedAt=CASE WHEN $status IN ('completed','failed','interrupted','unknown') THEN $now ELSE FinishedAt END
            WHERE ID=$id;", ct, ("$status", status), ("$error", (object?)error ?? DBNull.Value),
            ("$now", now), ("$id", requestId.ToString()));

        await DatabaseQueries.ExecuteAsync(connection, transaction, @"
            INSERT INTO RequestEvent (RequestID, Kind, SummaryMarkdown, Output, Error, CreatedAt)
            VALUES ($id, $status, $summary, $output, $error, $now);", ct,
            ("$id", requestId.ToString()), ("$status", status), ("$summary", status),
            ("$output", (object?)output ?? DBNull.Value), ("$error", (object?)error ?? DBNull.Value),
            ("$now", now));

        transaction.Commit();
    }

    /// <summary>
    /// The request and its ancestors (nearest first): who asked, from which session, and which session ran it.
    /// Bounded, so a corrupt parent loop cannot run forever.
    /// </summary>
    public async Task<IReadOnlyList<RequestLink>> GetChainAsync(Guid requestId, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH RECURSIVE chain(ID, Parent, Depth) AS (
                SELECT ID, ParentRequestID, 0 FROM WorkRequest WHERE ID=$id
                UNION ALL
                SELECT w.ID, w.ParentRequestID, c.Depth + 1
                FROM WorkRequest w JOIN chain c ON w.ID=c.Parent WHERE c.Depth < 16)
            SELECT w.ID, u.DiscordUserID, w.RequesterSessionID, w.TargetSessionID
            FROM chain c JOIN WorkRequest w ON w.ID=c.ID JOIN "User" u ON u.ID=w.RequesterUserID
            ORDER BY c.Depth;
            """;
        command.Parameters.AddWithValue("$id", requestId.ToString());
        var links = new List<RequestLink>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            links.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), Guid.Parse(reader.GetString(3))));
        return links;
    }

    /// <summary>A request sent by <paramref name="requesterSessionId"/>, with its latest output; null otherwise.</summary>
    public async Task<AgentRequestRecord?> GetSentRequestAsync(Guid requestId, Guid requesterSessionId,
        CancellationToken ct = default) =>
        (await ReadSentAsync("w.ID=$id AND w.RequesterSessionID=$requester", requestId, requesterSessionId, 1, true, ct))
            .SingleOrDefault();

    /// <summary>The most recent agent requests <paramref name="requesterSessionId"/> sent, newest first, without output.</summary>
    public Task<IReadOnlyList<AgentRequestRecord>> RecentSentAsync(Guid requesterSessionId, int limit,
        CancellationToken ct = default) =>
        ReadSentAsync("w.RequesterSessionID=$requester AND w.Kind='agent.delegate'", null, requesterSessionId,
            limit, false, ct);

    private async Task<IReadOnlyList<AgentRequestRecord>> ReadSentAsync(string filter, Guid? requestId,
        Guid requesterSessionId, int limit, bool withOutput, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        string output = withOutput
            ? "(SELECT e.Output FROM RequestEvent e WHERE e.RequestID=w.ID AND e.Output IS NOT NULL ORDER BY e.ID DESC LIMIT 1)"
            : "NULL";
        command.CommandText = $"""
            SELECT w.ID, w.TargetSessionID, s.SessionName, w.Status, w.Error, w.Prompt, w.CreatedAt, w.FinishedAt,
                w.ParentRequestID, {output}
            FROM WorkRequest w LEFT JOIN Session s ON s.ID=w.TargetSessionID
            WHERE {filter}
            ORDER BY w.CreatedAt DESC LIMIT $limit;
            """;
        if (requestId is { } id) command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$requester", requesterSessionId.ToString());
        command.Parameters.AddWithValue("$limit", limit);
        var records = new List<AgentRequestRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            records.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : Guid.Parse(reader.GetString(8)),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        return records;
    }
}

/// <summary>One step of a request chain. SenderId is the Discord user the request runs on behalf of.</summary>
public sealed record RequestLink(Guid RequestId, string SenderId, Guid? RequesterSessionId, Guid TargetSessionId);

public sealed record AgentRequestRecord(Guid RequestId, Guid TargetSessionId, string? TargetName, string Status,
    string? Error, string Prompt, string CreatedAt, string? FinishedAt, Guid? ParentRequestId, string? Output);
