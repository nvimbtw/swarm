using System.Text.Json;
using Microsoft.Data.Sqlite;
using Swarm.Server.Classi;

namespace Swarm.Server.Db.Repositories;

/// <summary>
/// One ask-and-wait question. State is <c>open</c>, then <c>answered</c> (recorded, waiting for delivery),
/// <c>delivered</c> or <c>delivery_unknown</c>; or <c>expired</c> when nobody answered in time.
/// </summary>
public sealed record QuestionRecord(long Id, Guid SessionId, Guid? RequestId, ulong ChannelId, ulong? MessageId,
    string Text, IReadOnlyList<string> Options, string State, string? Answer, string? AnsweredById,
    string? AnsweredByName, Guid? AnswerRequestId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    DateTimeOffset? AnsweredAt)
{
    public bool IsOpenAt(DateTimeOffset now) => State == "open" && ExpiresAt > now;
}

public sealed class QuestionRepository(DatabaseService database)
{
    private const string Columns = """
        q.ID, q.SessionID, q.RequestID, q.DiscordChannelID, q.DiscordMessageID, q.Text, q.Options, q.State,
        q.Answer, u.DiscordUserID, u.Name, q.AnswerRequestID, q.CreatedAt, q.ExpiresAt, q.AnsweredAt
        """;

    public async Task<long> CreateAsync(Guid sessionId, Guid? requestId, ulong channelId, string text,
        IReadOnlyList<string> options, DateTimeOffset createdAt, DateTimeOffset expiresAt, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        // ThreadID links the question to a thread Swarm already tracks (a #jira post, a document thread).
        command.CommandText = """
            INSERT INTO Question (SessionID, RequestID, ThreadID, DiscordChannelID, Text, Options, State,
                CreatedAt, ExpiresAt)
            VALUES ($session, $request,
                (SELECT ID FROM Thread WHERE DiscordThreadID=$channel AND DeletedAt IS NULL),
                $channel, $text, $options, 'open', $created, $expires)
            RETURNING ID;
            """;
        Add(command, ("$session", sessionId.ToString()), ("$request", requestId?.ToString()),
            ("$channel", channelId.ToString()), ("$text", text),
            ("$options", options.Count == 0 ? null : JsonSerializer.Serialize(options)),
            ("$created", Format(createdAt)), ("$expires", Format(expiresAt)));
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public Task SetMessageAsync(long id, ulong messageId, CancellationToken ct) =>
        ExecuteAsync("UPDATE Question SET DiscordMessageID=$message WHERE ID=$id;", ct,
            ("$message", messageId.ToString()), ("$id", id));

    /// <summary>Removes a question whose Discord message was never posted.</summary>
    public Task DeleteAsync(long id, CancellationToken ct) =>
        ExecuteAsync("DELETE FROM Question WHERE ID=$id AND State='open';", ct, ("$id", id));

    public async Task<int> CountOpenAsync(Guid sessionId, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Question WHERE SessionID=$session AND State='open' AND ExpiresAt>$now;";
        Add(command, ("$session", sessionId.ToString()), ("$now", Format(now)));
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    }

    public async Task<QuestionRecord?> GetAsync(long id, CancellationToken ct) =>
        (await ReadAsync("q.ID=$id", ct, ("$id", id))).SingleOrDefault();

    public async Task<QuestionRecord?> FindByMessageAsync(ulong messageId, CancellationToken ct) =>
        (await ReadAsync("q.DiscordMessageID=$message", ct, ("$message", messageId.ToString()))).SingleOrDefault();

    /// <summary>Open questions past their expiry.</summary>
    public Task<IReadOnlyList<QuestionRecord>> DueAsync(DateTimeOffset now, CancellationToken ct) =>
        ReadAsync("q.State='open' AND q.ExpiresAt<=$now", ct, ("$now", Format(now)));

    /// <summary>Answers recorded while the session could not take them, oldest first.</summary>
    public Task<IReadOnlyList<QuestionRecord>> PendingAsync(Guid sessionId, CancellationToken ct) =>
        ReadAsync("q.SessionID=$session AND q.State='answered'", ct, ("$session", sessionId.ToString()));

    /// <summary>
    /// Records the first answer. Only one caller can move a question out of <c>open</c>, so the first answer wins.
    /// AnsweredByMemberID is the answerer's active membership in the session's project server, when there is one
    /// (a session owner answering in an unprovisioned project has none).
    /// </summary>
    public async Task<bool> TryAnswerAsync(long id, string userId, string userName, string answer, string reference,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        long user = await DatabaseQueries.EnsureUserAsync(connection, transaction, userId, ct);
        await DatabaseQueries.ExecuteAsync(connection, transaction,
            "UPDATE \"User\" SET Name=$name WHERE ID=$user AND $name<>'';", ct, ("$name", userName), ("$user", user));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Question SET State='answered', Answer=$answer, AnsweredByUserID=$user,
                AnsweredByMemberID=(SELECT m.ID FROM Member m JOIN Project p ON p.ServerID=m.ServerID
                    JOIN Session s ON s.ProjectId=p.Key
                    WHERE s.ID=Question.SessionID AND m.UserID=$user AND m.LeftAt IS NULL),
                AnswerReference=$reference, AnsweredAt=$now
            WHERE ID=$id AND State='open' AND ExpiresAt>$now;
            """;
        Add(command, ("$answer", answer), ("$user", user), ("$reference", reference), ("$now", Format(now)),
            ("$id", id));
        bool won = await command.ExecuteNonQueryAsync(ct) == 1;
        transaction.Commit();
        return won;
    }

    /// <summary>Moves an answered question to <c>delivered</c> or <c>delivery_unknown</c>.</summary>
    public Task SetDeliveredAsync(long id, string state, Guid? requestId, CancellationToken ct) =>
        ExecuteAsync("UPDATE Question SET State=$state, AnswerRequestID=$request WHERE ID=$id AND State='answered';",
            ct, ("$state", state), ("$request", requestId?.ToString()), ("$id", id));

    public async Task<bool> ExpireAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Question SET State='expired' WHERE ID=$id AND State='open' AND ExpiresAt<=$now;";
        Add(command, ("$id", id), ("$now", Format(now)));
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    /// <summary>The stored registration of a session that is not connected, for answer permission checks.</summary>
    public async Task<RegisteredSession?> GetStoredSessionAsync(Guid sessionId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT u.DiscordUserID, m.ClientMachineKey, m.Name, s.SessionName, s.ProjectId, h.Name, s.Mode, s.Control
            FROM Session s JOIN "User" u ON u.ID=s.OwnerUserID JOIN Machine m ON m.ID=s.MachineID
            JOIN Harness h ON h.ID=s.HarnessID WHERE s.ID=$id;
            """;
        Add(command, ("$id", sessionId.ToString()));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(sessionId, Guid.Empty, new(reader.GetString(0), reader.GetString(1), reader.GetString(2)),
            reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), default,
            reader.GetInt64(7) == 1);
    }

    private async Task<IReadOnlyList<QuestionRecord>> ReadAsync(string filter, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {Columns} FROM Question q LEFT JOIN "User" u ON u.ID=q.AnsweredByUserID
            WHERE {filter} ORDER BY q.ID;
            """;
        Add(command, parameters);
        var questions = new List<QuestionRecord>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            questions.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
                ulong.TryParse(reader.GetString(3), out var channel) ? channel : 0,
                reader.IsDBNull(4) ? null : ulong.Parse(reader.GetString(4)), reader.GetString(5),
                reader.IsDBNull(6) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [],
                reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : Guid.Parse(reader.GetString(11)),
                DateTimeOffset.Parse(reader.GetString(12)), DateTimeOffset.Parse(reader.GetString(13)),
                reader.IsDBNull(14) ? null : DateTimeOffset.Parse(reader.GetString(14))));
        return questions;
    }

    private async Task ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await DatabaseQueries.ExecuteAsync(connection, null, sql, ct, parameters);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return connection;
    }

    private static void Add(SqliteCommand command, params (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    /// <summary>UTC, fixed width, so stored times compare correctly as text.</summary>
    public static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
}
