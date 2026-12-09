using Microsoft.Data.Sqlite;
using Swarm.Server.Workspace;

namespace Swarm.Server.Db.Repositories;

public sealed partial class WorkspaceRepository
{
    private static async Task<(object Result, long Id, string Title)> WriteAsync(SqliteConnection connection,
        SqliteTransaction transaction, string action, long projectId, long memberId, Guid sessionId,
        WorkspaceRequest request, CancellationToken ct)
    {
        async Task Execute(string sql, params (string Name, object? Value)[] args) =>
            await DatabaseQueries.ExecuteAsync(connection, transaction, sql, ct, args);
        async Task<long> Scalar(string sql, params (string Name, object? Value)[] args) =>
            await DatabaseQueries.ScalarLongAsync(connection, transaction, sql, ct, args);

        WorkspaceItem? old = null;
        if (action != "create")
        {
            old = await GetAsync(connection, transaction, projectId, request.Id!.Value, ct);
            if (old.Version != request.ExpectedVersion) throw new WorkspaceException("version_conflict_read_again");
        }

        string now = DateTimeOffset.UtcNow.ToString("O");
        long id = old?.Id ?? 0;
        string title = request.Title?.Trim() ?? old?.Title ?? "";
        if (action == "create")
        {
            await Execute("""
                INSERT INTO Document (ProjectID, Title, CreatedAt, UpdatedAt)
                VALUES ($project, $title, $now, $now);
                """, ("$project", projectId), ("$title", title), ("$now", now));
            id = await Scalar("SELECT last_insert_rowid();");
        }
        else if (action == "update")
            await Execute("UPDATE Document SET Title=$title, UpdatedAt=$now, Version=Version+1 WHERE ID=$id;",
                ("$id", id), ("$title", title), ("$now", now));
        else
            await Execute("UPDATE Document SET DeletedAt=$now, UpdatedAt=$now, Version=Version+1 WHERE ID=$id;",
                ("$now", now), ("$id", id));

        if (action != "delete")
            await Execute("""
                INSERT INTO DocumentRevision (DocumentID, RevisionNo, Markdown, AuthorMemberID, AuthorSessionID, PublishState, CreatedAt)
                VALUES ($id, $version, $markdown, $member, $session, 'pending', $now);
                """, ("$id", id), ("$version", (old?.Version ?? 0) + 1),
                ("$markdown", request.Markdown ?? old?.Markdown ?? ""), ("$member", memberId),
                ("$session", sessionId.ToString()), ("$now", now));
        object result = action == "delete"
            ? new { id, deleted = true, version = old!.Version + 1 }
            : new { item = await GetAsync(connection, transaction, projectId, id, ct) };
        return (result, id, title);
    }
}
