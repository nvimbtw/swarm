
using Swarm.Server.Classi;

namespace Swarm.Server.Db.Repositories;

public sealed class SessionRepository(DatabaseService database)
{
    public async Task RegisterSessionAsync(InstallationIdentity identity, SessionRegistration request,
        CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();

        long userId = await DatabaseQueries.EnsureUserAsync(connection, transaction, identity.OwnerId, ct);
        long machineId = await DatabaseQueries.EnsureMachineAsync(
            connection, transaction, userId, identity.MachineId, identity.MachineName, ct);
        long harnessId = await DatabaseQueries.EnsureHarnessAsync(connection, transaction, request.Harness, ct);

        long existing = await DatabaseQueries.ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM Session WHERE ID=$id;", ct,
            ("$id", request.SessionId.ToString()));

        long matching = await DatabaseQueries.ScalarLongAsync(connection, transaction,
            "SELECT COUNT(*) FROM Session WHERE ID=$id AND OwnerUserID=$owner AND MachineID=$machine;",
            ct, ("$id", request.SessionId.ToString()), ("$owner", userId), ("$machine", machineId));

        if (existing > 0 && matching == 0)
            throw new InvalidOperationException("Session ID is already owned by another installation.");

        string now = DateTimeOffset.UtcNow.ToString("O");

        await DatabaseQueries.ExecuteAsync(connection, transaction, @"
            INSERT INTO Session (ID, OwnerUserID, MachineID, HarnessID, SessionName, ProjectId, Control,
                WorkspacePath, Mode, ConnectionState, ActivityState, ConnectedAt, LastSeenAt, DisconnectedAt)
            VALUES ($id, $owner, $machine, $harness, $name, $project, $control,
                '', $mode, 'connected', 'idle', $now, $now, NULL)
            ON CONFLICT(ID) DO UPDATE SET OwnerUserID=excluded.OwnerUserID, MachineID=excluded.MachineID,
                HarnessID=excluded.HarnessID, SessionName=excluded.SessionName, ProjectId=excluded.ProjectId,
                Control=excluded.Control, Mode=excluded.Mode, ConnectionState='connected',
                ConnectedAt=excluded.ConnectedAt, LastSeenAt=excluded.LastSeenAt, DisconnectedAt=NULL;",
            ct, ("$id", request.SessionId.ToString()), ("$owner", userId), ("$machine", machineId),
            ("$harness", harnessId), ("$name", request.Name), ("$project", request.ProjectId),
            ("$control", request.Control ? 1 : 0), ("$mode", request.Mode), ("$now", now));

        await DatabaseQueries.ExecuteAsync(connection, transaction, """
            UPDATE Session SET WorkspaceProjectID=(
                SELECT p.ID FROM Project p JOIN Member m ON m.ServerID=p.ServerID
                WHERE p.Key=$project AND m.UserID=$user AND m.LeftAt IS NULL),
                OwnerMemberID=(SELECT m.ID FROM Member m JOIN Project p ON p.ServerID=m.ServerID
                WHERE p.Key=$project AND m.UserID=$user AND m.LeftAt IS NULL)
            WHERE ID=$id;
            """, ct, ("$project", request.ProjectId), ("$user", userId), ("$id", request.SessionId.ToString()));
        transaction.Commit();
    }

    /// <summary>
    /// Swarm-mode access for <paramref name="callerId"/> to a session owned by <paramref name="ownerId"/> under
    /// <paramref name="projectKey"/>. Null means the project is not set up for this owner (no provisioned project,
    /// or the owner is not an active member of its server), so the session falls back to owner-only.
    /// Membership is read live, like workspace tools, so revoking a member takes effect immediately.
    /// </summary>
    public async Task<SwarmProjectAccess?> GetSwarmProjectAccessAsync(string projectKey, string ownerId,
        string callerId, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.Name, EXISTS(SELECT 1 FROM Member m JOIN "User" u ON u.ID=m.UserID
                WHERE m.ServerID=p.ServerID AND u.DiscordUserID=$caller AND m.LeftAt IS NULL)
            FROM Project p
            WHERE p.Key=$key AND EXISTS(SELECT 1 FROM Member m JOIN "User" u ON u.ID=m.UserID
                WHERE m.ServerID=p.ServerID AND u.DiscordUserID=$owner AND m.LeftAt IS NULL);
            """;
        command.Parameters.AddWithValue("$key", projectKey);
        command.Parameters.AddWithValue("$owner", ownerId);
        command.Parameters.AddWithValue("$caller", callerId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.GetInt64(1) == 1) : null;
    }

    /// <summary>
    /// Every (project key, owner Discord ID) pair whose Swarm sessions <paramref name="callerId"/> may prompt:
    /// projects on servers where both the caller and the owner are active members. One query for pickers.
    /// </summary>
    public async Task<HashSet<(string ProjectKey, string OwnerId)>> GetSwarmPeersAsync(string callerId,
        CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.Key, ou.DiscordUserID FROM Project p
            JOIN Member cm ON cm.ServerID=p.ServerID AND cm.LeftAt IS NULL
            JOIN "User" cu ON cu.ID=cm.UserID AND cu.DiscordUserID=$caller
            JOIN Member om ON om.ServerID=p.ServerID AND om.LeftAt IS NULL
            JOIN "User" ou ON ou.ID=om.UserID;
            """;
        command.Parameters.AddWithValue("$caller", callerId);
        var peers = new HashSet<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) peers.Add((reader.GetString(0), reader.GetString(1)));
        return peers;
    }

    public async Task SetSessionStateAsync(Guid sessionId, string state, CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);

        string now = DateTimeOffset.UtcNow.ToString("O");

        await DatabaseQueries.ExecuteAsync(connection, null, @"
            UPDATE Session SET ConnectionState=$state, LastSeenAt=$now,
                DisconnectedAt=CASE WHEN $state='disconnected' THEN $now ELSE NULL END
            WHERE ID=$id;", ct, ("$state", state), ("$now", now), ("$id", sessionId.ToString()));
    }

    public async Task DisconnectAllSessionsAsync(CancellationToken ct = default)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);

        string now = DateTimeOffset.UtcNow.ToString("O");

        await DatabaseQueries.ExecuteAsync(connection, null,
            "UPDATE Session SET ConnectionState='disconnected', DisconnectedAt=$now WHERE ConnectionState='connected';",
            ct, ("$now", now));
    }
}
