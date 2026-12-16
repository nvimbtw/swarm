using Microsoft.Data.Sqlite;
using NetCord;
using NetCord.Rest;
using Swarm.Server.Db;

namespace Swarm.Server.Workspace;

public sealed class WorkspaceDiscordPublisher(DatabaseService database, RestClient rest,
    ILogger<WorkspaceDiscordPublisher> logger) : IWorkspaceDiscordPublisher
{
    public async Task AfterDocumentWriteAsync(long projectId, string action, long documentId, string title,
        CancellationToken ct)
    {
        try
        {
            await PublishDocumentChangeAsync(projectId, action, documentId, title, ct);
        }
        catch (Exception error) when (IsDiscordFailure(error, ct))
        {
            logger.LogWarning(error,
                "Could not publish document {DocumentId} change to Discord; pending revisions will be retried.",
                documentId);
        }
    }

    private async Task PublishDocumentChangeAsync(long projectId, string action, long documentId, string title,
        CancellationToken ct)
    {
        try
        {
            await PublishWorkspaceChangeAsync(projectId, entity, action, itemId, title, status, ct);
        }
        catch (Exception error) when (entity == "document" &&
            (error is RestException or HttpRequestException ||
             error is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning(error,
                "Could not publish document {DocumentId} change; pending revisions will be retried later.",
                itemId);
        }
    }

    private async Task PublishWorkspaceChangeAsync(long projectId, string entity, string action, long itemId,
        string title, string? status, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);

        using var mapping = connection.CreateCommand();
        mapping.CommandText = """
            SELECT t.ID, t.DiscordThreadID
            FROM Document d
            JOIN Thread t ON t.ID=d.ThreadID
            WHERE d.ID=$id AND d.ProjectID=$project;
            """;
        mapping.Parameters.AddWithValue("$id", documentId);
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

        threadId ??= await EnsureThreadAsync(connection, projectId, documentId, title, ct);
        if (threadId is not ulong destination)
            return;

        string content = action == "create"
            ? $"Document created: **{title}**"
            : $"Document updated: **{title}**";
        await rest.SendMessageAsync(destination, new MessageProperties { Content = content }, cancellationToken: ct);
    }

    public async Task PublishPendingDocumentsAsync(long projectId, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        string staleBefore = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
<<<<<<< Updated upstream
        var revisions = await ReadPendingRevisionsAsync(connection, projectId, staleBefore, ct);
        var blockedDocuments = new HashSet<long>();
=======
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.DocumentID, r.RevisionNo, r.Markdown, d.Title,
                   t.DiscordThreadID
            FROM DocumentRevision r
            JOIN Document d ON d.ID=r.DocumentID
            LEFT JOIN Thread t ON t.ID=d.ThreadID
            WHERE d.ProjectID=$project AND d.DeletedAt IS NULL
              AND (r.PublishState='pending'
                   OR (r.PublishState='publishing' AND r.PublishClaimedAt<$staleBefore))
            ORDER BY r.DocumentID, r.RevisionNo;
            """;
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$staleBefore", staleBefore);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var revisions = new List<(long DocumentId, int RevisionNo, string Markdown, string Title,
            ulong? ThreadId)>();
        while (await reader.ReadAsync(ct))
        {
            ulong? threadId = reader[4] is DBNull ? null :
                ulong.TryParse((string)reader[4], out var id) ? id : null;
            revisions.Add((reader.GetInt64(0), reader.GetInt32(1), (string)reader[2],
                (string)reader[3], threadId));
        }
        await reader.DisposeAsync();
>>>>>>> Stashed changes

        var blockedDocuments = new HashSet<long>();
        foreach (var revision in revisions)
        {
            if (blockedDocuments.Contains(revision.DocumentId))
                continue;

            string claimTime = DateTimeOffset.UtcNow.ToString("O");
            if (!await TryClaimRevisionAsync(connection, revision.DocumentId, revision.RevisionNo,
                claimTime, staleBefore, ct))
                continue;

            try
            {
                ulong? threadId = revision.ThreadId;
                if (threadId is null)
<<<<<<< Updated upstream
                    threadId = await EnsureThreadAsync(connection, projectId, revision.DocumentId,
                        revision.Title, ct);
=======
                    threadId = await EnsureThreadAsync(connection, projectId, "document", revision.DocumentId,
                        revision.Title, "Document", ct);
>>>>>>> Stashed changes
                if (threadId is not ulong destination)
                {
                    await ReleaseRevisionClaimAsync(connection, revision.DocumentId, revision.RevisionNo,
                        claimTime, ct);
                    continue;
                }

                var parts = Split(revision.Markdown, 1800);
                var publishedParts = await ReadPublishedPartsAsync(connection, revision.DocumentId,
                    revision.RevisionNo, ct);
                for (int index = 0; index < parts.Count; index++)
                {
                    if (publishedParts.Contains(index))
                        continue;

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
                    UPDATE DocumentRevision
                    SET PublishState='published', PublishClaimedAt=NULL
                    WHERE DocumentID=$document AND RevisionNo=$revision
                      AND PublishState='publishing' AND PublishClaimedAt=$claim;
                    """;
                published.Parameters.AddWithValue("$document", revision.DocumentId);
                published.Parameters.AddWithValue("$revision", revision.RevisionNo);
                published.Parameters.AddWithValue("$claim", claimTime);
                await published.ExecuteNonQueryAsync(ct);
            }
<<<<<<< Updated upstream
            catch (Exception error) when (IsDiscordFailure(error, ct))
=======
            catch (Exception error) when (error is RestException or HttpRequestException ||
                error is OperationCanceledException && !ct.IsCancellationRequested)
>>>>>>> Stashed changes
            {
                logger.LogWarning(error,
                    "Could not publish document {DocumentId} revision {RevisionNo}; it will remain pending.",
                    revision.DocumentId, revision.RevisionNo);
                blockedDocuments.Add(revision.DocumentId);
                await ReleaseRevisionClaimAsync(connection, revision.DocumentId, revision.RevisionNo,
                    claimTime, CancellationToken.None);
            }
            catch
            {
                await ReleaseRevisionClaimAsync(connection, revision.DocumentId, revision.RevisionNo,
                    claimTime, CancellationToken.None);
                throw;
            }
        }
    }

<<<<<<< Updated upstream
    private static async Task<List<PendingRevision>> ReadPendingRevisionsAsync(SqliteConnection connection,
        long projectId, string staleBefore, CancellationToken ct)
=======
    internal static async Task<bool> TryClaimRevisionAsync(SqliteConnection connection, long documentId,
        int revisionNo, string claimTime, string staleBefore, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DocumentRevision
            SET PublishState='publishing', PublishClaimedAt=$claim
            WHERE DocumentID=$document AND RevisionNo=$revision
              AND (PublishState='pending'
                   OR (PublishState='publishing' AND PublishClaimedAt<$staleBefore));
            """;
        command.Parameters.AddWithValue("$claim", claimTime);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        command.Parameters.AddWithValue("$staleBefore", staleBefore);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    internal static async Task ReleaseRevisionClaimAsync(SqliteConnection connection, long documentId,
        int revisionNo, string claimTime, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DocumentRevision
            SET PublishState='pending', PublishClaimedAt=NULL
            WHERE DocumentID=$document AND RevisionNo=$revision
              AND PublishState='publishing' AND PublishClaimedAt=$claim;
            """;
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        command.Parameters.AddWithValue("$claim", claimTime);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<int>> ReadPublishedPartsAsync(SqliteConnection connection,
        long documentId, int revisionNo, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PartIndex FROM DocumentMessage
            WHERE DocumentID=$document AND RevisionNo=$revision;
            """;
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        var parts = new HashSet<int>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            parts.Add(reader.GetInt32(0));
        return parts;
    }

    private async Task<ulong?> EnsureThreadAsync(SqliteConnection connection, long projectId, string entity,
        long itemId, string title, string table, CancellationToken ct)
>>>>>>> Stashed changes
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.DocumentID, r.RevisionNo, r.Markdown, d.Title, t.DiscordThreadID
            FROM DocumentRevision r
            JOIN Document d ON d.ID=r.DocumentID
            LEFT JOIN Thread t ON t.ID=d.ThreadID
            WHERE d.ProjectID=$project AND d.DeletedAt IS NULL
              AND (r.PublishState='pending'
                   OR (r.PublishState='publishing' AND r.PublishClaimedAt<$staleBefore))
            ORDER BY r.DocumentID, r.RevisionNo;
            """;
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$staleBefore", staleBefore);
        var revisions = new List<PendingRevision>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ulong? threadId = reader[4] is DBNull ? null :
                ulong.TryParse((string)reader[4], out var id) ? id : null;
            revisions.Add(new(reader.GetInt64(0), reader.GetInt32(1), (string)reader[2],
                (string)reader[3], threadId));
        }
        return revisions;
    }

    internal static async Task<bool> TryClaimRevisionAsync(SqliteConnection connection, long documentId,
        int revisionNo, string claimTime, string staleBefore, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DocumentRevision
            SET PublishState='publishing', PublishClaimedAt=$claim
            WHERE DocumentID=$document AND RevisionNo=$revision
              AND (PublishState='pending'
                   OR (PublishState='publishing' AND PublishClaimedAt<$staleBefore));
            """;
        command.Parameters.AddWithValue("$claim", claimTime);
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        command.Parameters.AddWithValue("$staleBefore", staleBefore);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    internal static async Task ReleaseRevisionClaimAsync(SqliteConnection connection, long documentId,
        int revisionNo, string claimTime, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DocumentRevision
            SET PublishState='pending', PublishClaimedAt=NULL
            WHERE DocumentID=$document AND RevisionNo=$revision
              AND PublishState='publishing' AND PublishClaimedAt=$claim;
            """;
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        command.Parameters.AddWithValue("$claim", claimTime);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<HashSet<int>> ReadPublishedPartsAsync(SqliteConnection connection,
        long documentId, int revisionNo, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PartIndex FROM DocumentMessage
            WHERE DocumentID=$document AND RevisionNo=$revision;
            """;
        command.Parameters.AddWithValue("$document", documentId);
        command.Parameters.AddWithValue("$revision", revisionNo);
        var parts = new HashSet<int>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            parts.Add(reader.GetInt32(0));
        return parts;
    }

    private async Task<ulong?> EnsureThreadAsync(SqliteConnection connection, long projectId,
        long documentId, string title, CancellationToken ct)
    {
        using var channel = connection.CreateCommand();
        channel.CommandText = """
            SELECT DiscordChannelID FROM Channel
            WHERE ProjectID=$project AND Name='docs' AND DiscordChannelID IS NOT NULL
            ORDER BY ID LIMIT 1;
            """;
        channel.Parameters.AddWithValue("$project", projectId);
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
            """;
        insert.Parameters.AddWithValue("$thread", thread.Id.ToString());
        insert.Parameters.AddWithValue("$title", title);
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        insert.Parameters.AddWithValue("$channel", channelIdText);
        await insert.ExecuteNonQueryAsync(ct);
        long threadRowId = await ScalarAsync(connection, "SELECT ID FROM Thread WHERE DiscordThreadID=$thread;",
            ("$thread", thread.Id.ToString()), ct);

        using var attach = connection.CreateCommand();
        attach.CommandText = "UPDATE Document SET ThreadID=$threadRow WHERE ID=$id;";
        attach.Parameters.AddWithValue("$threadRow", threadRowId);
        attach.Parameters.AddWithValue("$id", documentId);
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

    private static bool IsDiscordFailure(Exception error, CancellationToken ct) =>
        error is RestException or HttpRequestException ||
        error is OperationCanceledException && !ct.IsCancellationRequested;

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
            return [""];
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

    private sealed record PendingRevision(long DocumentId, int RevisionNo, string Markdown, string Title,
        ulong? ThreadId);
}
