using Swarm.Server.Classi;

namespace Swarm.Server.Db.Repositories;

/// <summary>A stored default; <see cref="ChannelId"/> is null for the personal ("everywhere") default.</summary>
public sealed record WorkerDefaultEntry(string? ChannelId, Guid SessionId, string SessionName);

/// <summary>
/// One person's default (<see cref="ChannelId"/> null = personal), with the stored session facts needed to decide,
/// even while the session is offline, whether a viewer may see it.
/// </summary>
public sealed record ChannelWorkerDefault(string? ChannelId, string UserId, Guid SessionId, string SessionName, string OwnerId,
    string MachineKey, string MachineName, string Harness, string ProjectId, string Mode, bool Control);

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

    /// <summary>
    /// Every user's default for exactly this channel/thread, oldest first, plus <paramref name="viewerId"/>'s own
    /// personal default. Other people's personal defaults are never listed.
    /// </summary>
    public async Task<IReadOnlyList<ChannelWorkerDefault>> ListChannelAsync(string channelId, string viewerId,
        CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT w.DiscordChannelID, u.DiscordUserID, s.ID, s.SessionName, o.DiscordUserID, m.ClientMachineKey, m.Name, h.Name,
                s.ProjectId, s.Mode, s.Control
            FROM WorkerDefault w
            JOIN "User" u ON u.ID=w.UserID
            JOIN Session s ON s.ID=w.SessionID
            JOIN "User" o ON o.ID=s.OwnerUserID
            JOIN Machine m ON m.ID=s.MachineID
            JOIN Harness h ON h.ID=s.HarnessID
            WHERE w.DiscordChannelID=$channel OR (w.DiscordChannelID IS NULL AND u.DiscordUserID=$viewer)
            ORDER BY w.CreatedAt, w.ID;
            """;
        command.Parameters.AddWithValue("$channel", channelId);
        command.Parameters.AddWithValue("$viewer", viewerId);
        var entries = new List<ChannelWorkerDefault>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            entries.Add(new(reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1),
                Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9),
                reader.GetInt64(10) != 0));
        return entries;
    }
}
