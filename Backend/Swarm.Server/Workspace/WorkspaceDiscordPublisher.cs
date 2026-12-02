using Microsoft.Data.Sqlite;
using NetCord;
using NetCord.Rest;
using Swarm.Server.Db;

namespace Swarm.Server.Workspace;

public sealed class WorkspaceDiscordPublisher(DatabaseService database, RestClient rest) : IWorkspaceDiscordPublisher
{
    public async Task AfterWriteAsync(long projectId, string entity, string action, long itemId, string title,
        string? status, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);

        string table = entity switch
        {
            "initiative" => "Initiative",
            "work_item" => "WorkItem",
            _ => "Document"
        };
        using var mapping = connection.CreateCommand();
        mapping.CommandText = $"""
            SELECT t.ID, t.DiscordThreadID
            FROM {table} e
            JOIN Thread t ON t.ID=e.ThreadID
            WHERE e.ID=$id AND e.ProjectID=$project;
            """;
        mapping.Parameters.AddWithValue("$id", itemId);
        mapping.Parameters.AddWithValue("$project", projectId);
        await using var reader = await mapping.ExecuteReaderAsync(ct);
        long? threadRowId = null;
        ulong? threadId = null;
        if (await reader.ReadAsync(ct))
        {
            threadRowId = reader.GetInt64(0);
            if (reader[1] is not DBNull && ulong.TryParse((string)reader[1], out var existing))
                threadId = existing;
        }
        await reader.DisposeAsync();

        if (action == "delete")
        {
            if (threadId is ulong deletedThreadId)
                await ArchiveThreadAsync(deletedThreadId, ct);
            if (threadRowId is long deletedRowId)
            {
                using var deleted = connection.CreateCommand();
                deleted.CommandText = "UPDATE Thread SET DeletedAt=$now WHERE ID=$id;";
                deleted.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                deleted.Parameters.AddWithValue("$id", deletedRowId);
                await deleted.ExecuteNonQueryAsync(ct);
            }
            return;
        }

        threadId ??= await EnsureThreadAsync(connection, projectId, entity, itemId, title, table, ct);
        if (threadId is not ulong destination)
            return;

        string prefix = entity switch
        {
            "initiative" => "Initiative",
            "work_item" => "Work item",
            _ => "Document"
        };
        string content = action == "create"
            ? $"{prefix} created: **{title}**"
            : $"{prefix} updated: **{title}**" + (status is null ? "" : $" ({status})");
        await rest.SendMessageAsync(destination, new MessageProperties { Content = content }, cancellationToken: ct);
    }

    public async Task PublishPendingDocumentsAsync(long projectId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.DocumentID, r.RevisionNo, r.Markdown, d.Title,
                   t.ID, t.DiscordThreadID
            FROM DocumentRevision r
            JOIN Document d ON d.ID=r.DocumentID
            LEFT JOIN Thread t ON t.ID=d.ThreadID
            WHERE d.ProjectID=$project AND d.DeletedAt IS NULL AND r.PublishState='pending'
            ORDER BY r.DocumentID, r.RevisionNo;
            """;
        command.Parameters.AddWithValue("$project", projectId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var revisions = new List<(long DocumentId, int RevisionNo, string Markdown, string Title,
            long? ThreadRowId, ulong? ThreadId)>();
        while (await reader.ReadAsync(ct))
        {
            ulong? threadId = reader[5] is DBNull ? null :
                ulong.TryParse((string)reader[5], out var id) ? id : null;
            revisions.Add((reader.GetInt64(0), reader.GetInt32(1), (string)reader[2],
                (string)reader[3], reader[4] is DBNull ? null : reader.GetInt64(4), threadId));
        }
        await reader.DisposeAsync();

        foreach (var revision in revisions)
        {
            ulong? threadId = revision.ThreadId;
            if (threadId is null)
                threadId = await EnsureThreadAsync(connection, projectId, "document", revision.DocumentId,
                    revision.Title, "Document", ct);
            if (threadId is not ulong destination)
                continue;

            var parts = Split(revision.Markdown, 1800);
            for (int index = 0; index < parts.Count; index++)
            {
                var message = await rest.SendMessageAsync(destination,
                    new MessageProperties
                    {
                        Content = $"**Revision {revision.RevisionNo} - part {index + 1}/{parts.Count}**\n{parts[index]}"
                    },
                    cancellationToken: ct);
                using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO DocumentMessage (DocumentID, RevisionNo, PartIndex, DiscordMessageID, PublishedAt)
                    VALUES ($document, $revision, $part, $message, $now);
                    """;
                insert.Parameters.AddWithValue("$document", revision.DocumentId);
                insert.Parameters.AddWithValue("$revision", revision.RevisionNo);
                insert.Parameters.AddWithValue("$part", index);
                insert.Parameters.AddWithValue("$message", message.Id.ToString());
                insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                await insert.ExecuteNonQueryAsync(ct);
            }

            using var published = connection.CreateCommand();
            published.CommandText = """
                UPDATE DocumentRevision SET PublishState='published'
                WHERE DocumentID=$document AND RevisionNo=$revision;
                """;
            published.Parameters.AddWithValue("$document", revision.DocumentId);
            published.Parameters.AddWithValue("$revision", revision.RevisionNo);
            await published.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task<ulong?> EnsureThreadAsync(SqliteConnection connection, long projectId, string entity,
        long itemId, string title, string table, CancellationToken ct)
    {
        string channelType = entity switch
        {
            "initiative" => "initiatives",
            "work_item" => "work_item",
            "document" => "docs",
            _ => entity
        };
        using var channel = connection.CreateCommand();
        channel.CommandText = """
            SELECT DiscordChannelID FROM Channel
            WHERE ProjectID=$project AND (
                ($entity='work_item' AND Type IN ('issue','feature'))
                OR Name=$channelName
            ) AND DiscordChannelID IS NOT NULL
            ORDER BY ID LIMIT 1;
            """;
        channel.Parameters.AddWithValue("$project", projectId);
        channel.Parameters.AddWithValue("$entity", entity);
        channel.Parameters.AddWithValue("$channelName", channelType);
        var channelValue = await channel.ExecuteScalarAsync(ct);
        if (channelValue is not string channelIdText || !ulong.TryParse(channelIdText, out var channelId))
            return null;
        if (await rest.GetChannelAsync(channelId, cancellationToken: ct) is not TextGuildChannel textChannel)
            return null;

        var thread = await textChannel.CreateGuildThreadAsync(
            new GuildThreadProperties(title), null, ct);

        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO Thread (ChannelID, DiscordThreadID, Title, CreatedAt)
            SELECT ID, $thread, $title, $now FROM Channel
            WHERE DiscordChannelID=$channel;
            SELECT last_insert_rowid();
            """;
        insert.Parameters.AddWithValue("$thread", thread.Id.ToString());
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        insert.Parameters.AddWithValue("$channel", channelIdText);
        await insert.ExecuteScalarAsync(ct);
        long threadRowId = await ScalarAsync(connection, "SELECT ID FROM Thread WHERE DiscordThreadID=$thread;",
            ("$thread", thread.Id.ToString()), ct);

        using var attach = connection.CreateCommand();
        attach.CommandText = $"UPDATE {table} SET ThreadID=$threadRow WHERE ID=$id;";
        attach.Parameters.AddWithValue("$threadRow", threadRowId);
        attach.Parameters.AddWithValue("$id", itemId);
        await attach.ExecuteNonQueryAsync(ct);
        return thread.Id;
    }

    private async Task ArchiveThreadAsync(ulong threadId, CancellationToken ct)
    {
        if (await rest.GetChannelAsync(threadId, cancellationToken: ct) is GuildThread thread)
            await thread.ModifyAsync(options => options
                .WithArchived(true)
                .WithLocked(true), null, ct);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql,
        (string Name, object? Value) parameter, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    private static List<string> Split(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new List<string> { "" };
        var parts = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int length = Math.Min(maxLength, text.Length - start);
            parts.Add(text.Substring(start, length));
            start += length;
        }
        return parts;
    }
}
