using Swarm.Server.Classi;
using Swarm.Server.Workspace;

namespace Swarm.Server.Db.Repositories;

/// <summary>
/// Versioned project documents. Initiatives and work items live in Jira (see JiraTracker); the old
/// Initiative/WorkItem tables are no longer written.
/// </summary>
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
        if (parts is not ["workspace", "document", "create" or "get" or "update" or "delete" or "list"])
            throw new WorkspaceException("unknown_workspace_operation");
        string action = parts[2];
        Validate(action, request);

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
        if (action is "create" or "update" or "delete")
        {
            var write = await WriteAsync(connection, transaction, action, projectId, memberId,
                session.SessionId, request, ct);
            result = write.Result;
            writtenId = write.Id;
            writtenTitle = write.Title;
        }
        else
        {
            result = action == "list"
                ? await ReadPageAsync(connection, transaction, projectId, request, ct)
                : new { item = await GetAsync(connection, transaction, projectId, request.Id!.Value, ct) };
        }
        transaction.Commit();

        if (discord is not null)
        {
            if (writtenId is long id)
                await discord.AfterDocumentWriteAsync(projectId, action, id, writtenTitle!, ct);
            await discord.PublishPendingDocumentsAsync(projectId, ct);
        }
        return result;
    }
}
