using Microsoft.Data.Sqlite;
using Swarm.Server.Workspace;

namespace Swarm.Server.Db.Repositories;

public sealed partial class WorkspaceRepository
{
    private static async Task<WorkspacePage> ReadPageAsync(SqliteConnection connection,
        SqliteTransaction transaction, long projectId, WorkspaceRequest request, CancellationToken ct)
    {
        const string where = "ProjectID=$project AND DeletedAt IS NULL AND Title LIKE $query ESCAPE '\\'";
        var parameters = new (string Name, object? Value)[]
        {
            ("$project", projectId), ("$query", "%" + EscapeLike(request.Query ?? "") + "%")
        };
        long total = await DatabaseQueries.ScalarLongAsync(connection, transaction,
            $"SELECT COUNT(*) FROM Document WHERE {where};", ct, parameters);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT * FROM Document WHERE {where} AND ID>$after ORDER BY ID LIMIT $limit;";
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        command.Parameters.AddWithValue("$after", request.AfterId);
        command.Parameters.AddWithValue("$limit", request.Limit + 1);
        var items = new List<WorkspaceItem>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) items.Add(Read(reader, summary: true));
        bool more = items.Count > request.Limit;
        if (more) items.RemoveAt(items.Count - 1);
        return new WorkspacePage(items, total, more ? items[^1].Id : null);
    }

    private static async Task<WorkspaceItem> GetAsync(SqliteConnection connection, SqliteTransaction transaction,
        long projectId, long id, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT d.*, r.Markdown FROM Document d
            JOIN DocumentRevision r ON r.DocumentID=d.ID AND r.RevisionNo=d.Version
            WHERE d.ID=$id AND d.ProjectID=$project AND d.DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$project", projectId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new WorkspaceException("item_not_found");
        return Read(reader, summary: false);
    }

    private static WorkspaceItem Read(SqliteDataReader reader, bool summary)
    {
        string? Text(string column) => reader[column] is DBNull ? null : (string)reader[column];
        return new WorkspaceItem(
            Id: reader.GetInt64(reader.GetOrdinal("ID")),
            ProjectId: reader.GetInt64(reader.GetOrdinal("ProjectID")),
            Title: Text("Title")!,
            Version: reader.GetInt32(reader.GetOrdinal("Version")),
            CreatedAt: Text("CreatedAt")!,
            UpdatedAt: Text("UpdatedAt")!,
            Markdown: summary ? null : Text("Markdown"));
    }

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
