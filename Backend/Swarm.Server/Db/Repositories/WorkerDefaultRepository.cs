using Swarm.Server.Classi;

namespace Swarm.Server.Db.Repositories;

/// <summary>A stored default; <see cref="ChannelId"/> is null for the personal ("everywhere") default.</summary>
public sealed record WorkerDefaultEntry(string? ChannelId, Guid SessionId, string SessionName);

public sealed class WorkerDefaultRepository(DatabaseService database)
{
    public async Task SetAsync(string discordUserId, string? channelId, Guid sessionId, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        long userId = await DatabaseQueries.EnsureUserAsync(connection, transaction, discordUserId, ct);
        string now = DateTimeOffset.UtcNow.ToString("O");
        // The conflict target names the partial unique index for this scope.
        string conflict = channelId is null
            ? "(UserID) WHERE DiscordChannelID IS NULL"
            : "(UserID, DiscordChannelID) WHERE DiscordChannelID IS NOT NULL";
        await DatabaseQueries.ExecuteAsync(connection, transaction, $"""
            INSERT INTO WorkerDefault (UserID, DiscordChannelID, SessionID, CreatedAt, UpdatedAt)
            VALUES ($user, $channel, $session, $now, $now)
            ON CONFLICT{conflict} DO UPDATE SET SessionID=excluded.SessionID, UpdatedAt=excluded.UpdatedAt;
            """, ct, ("$user", userId), ("$channel", channelId), ("$session", sessionId.ToString()), ("$now", now));
        transaction.Commit();
    }

    public async Task<bool> ClearAsync(string discordUserId, string? channelId, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM WorkerDefault
            WHERE UserID=(SELECT ID FROM "User" WHERE DiscordUserID=$user)
              AND DiscordChannelID IS $channel;
            """;
        command.Parameters.AddWithValue("$user", discordUserId);
        command.Parameters.AddWithValue("$channel", (object?)channelId ?? DBNull.Value);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>The caller's default for <paramref name="channelId"/> (if any) and their personal default (if any).</summary>
    public async Task<(WorkerDefaultEntry? Here, WorkerDefaultEntry? Everywhere)> GetAsync(string discordUserId,
        string channelId, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.DiscordChannelID, w.SessionID, s.SessionName
            FROM WorkerDefault w
            JOIN "User" u ON u.ID=w.UserID
            JOIN Session s ON s.ID=w.SessionID
            WHERE u.DiscordUserID=$user AND (w.DiscordChannelID=$channel OR w.DiscordChannelID IS NULL);
            """;
        command.Parameters.AddWithValue("$user", discordUserId);
        command.Parameters.AddWithValue("$channel", channelId);
        WorkerDefaultEntry? here = null, everywhere = null;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var entry = new WorkerDefaultEntry(reader.IsDBNull(0) ? null : reader.GetString(0),
                Guid.Parse(reader.GetString(1)), reader.GetString(2));
            if (entry.ChannelId is null) everywhere = entry; else here = entry;
        }
        return (here, everywhere);
    }
}
