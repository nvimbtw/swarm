using Microsoft.Data.Sqlite;
using Swarm.Server.Classi;
using Swarm.Server.Workspace;

namespace Swarm.Server.Db.Repositories;

public sealed partial class WorkspaceRepository : IWorkspaceRepository
{
    private readonly DatabaseService database;
    private readonly IWorkspaceDiscordPublisher? discord;

    public WorkspaceRepository(DatabaseService database, IWorkspaceDiscordPublisher? discord = null)
    {
        this.database = database;
        this.discord = discord;
    }

    public async Task<object> ExecuteAsync(RegisteredSession session, string kind, WorkspaceRequest request,
        CancellationToken ct)
    {
        var parts = kind.Split('.');
        if (parts.Length != 3 || parts[0] != "workspace" ||
            parts[1] is not ("initiative" or "work_item" or "document") ||
            parts[2] is not ("create" or "get" or "update" or "delete" or "list"))
            throw new WorkspaceException("unknown_workspace_operation");
        string entity = parts[1], action = parts[2];
        string table = entity switch { "initiative" => "Initiative", "work_item" => "WorkItem", _ => "Document" };
        Validate(entity, action, request);

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        // Project labels are preferences, never grants. Membership is provisioned by the server operator.
        long projectId, memberId;
        using (var access = connection.CreateCommand())
        {
            access.Transaction = transaction;
            access.CommandText = """
                SELECT p.ID, m.ID FROM Project p
                JOIN Member m ON m.ServerID=p.ServerID
                JOIN "User" u ON u.ID=m.UserID
                WHERE p.Key=$key AND u.DiscordUserID=$owner AND m.LeftAt IS NULL;
                """;
            access.Parameters.AddWithValue("$key", session.ProjectId);
            access.Parameters.AddWithValue("$owner", session.Identity.OwnerId);
            await using var reader = await access.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new WorkspaceException("project_unavailable_or_not_allowed");
            projectId = reader.GetInt64(0);
            memberId = reader.GetInt64(1);
        }

        object result;
        long? writtenId = null;
        string? writtenTitle = null;
        string? writtenStatus = null;
        if (action is "create" or "update" or "delete")
        {
            var write = await WriteAsync(connection, transaction, entity, table, action, projectId, memberId,
                session.SessionId, request, ct);
            result = write.Result;
            writtenId = write.Id;
            writtenTitle = request.Title?.Trim();
            writtenStatus = request.Status;
        }
        else
        {
            result = action == "list"
                ? await ReadPageAsync(connection, transaction, entity, table, projectId, request, ct)
                : new { item = await GetAsync(connection, transaction, entity, table, projectId, request.Id!.Value, ct) };
        }
        transaction.Commit();

        if (writtenId is long id && discord is not null)
        {
            string title = writtenTitle ?? await ReadTitleAsync(projectId, entity, id, ct);
            await discord.AfterWriteAsync(projectId, entity, action, id, title, writtenStatus, ct);
        }
        if (entity == "document" && discord is not null)
            await discord.PublishPendingDocumentsAsync(projectId, ct);
        return result;
    }

    private async Task<string> ReadTitleAsync(long projectId, string entity, long id, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        string table = entity switch
        {
            "initiative" => "Initiative",
            "work_item" => "WorkItem",
            _ => "Document"
        };
        command.CommandText = $"SELECT Title FROM {table} WHERE ID=$id AND ProjectID=$project;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$project", projectId);
        return Convert.ToString(await command.ExecuteScalarAsync(ct)) ?? $"#{id}";
    }
}
