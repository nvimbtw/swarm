using System.Text.Json;
using Microsoft.Data.Sqlite;
using Swarm.Server.Db;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

namespace Swarm.Server.Issues;

/// <summary>The issue's one Discord thread, as returned to agents.</summary>
public sealed record IssueThreadInfo(string Key, string ThreadId, string GuildId, string Url, bool Created,
    bool ForumPost);

/// <summary>A /track reply. Private replies are only shown to the person who ran the command.</summary>
public sealed record TrackReply(string Message, bool Private);

public sealed record JiraWebhookEvent(string Event, string? IssueId, string? IssueKey, JsonElement? Issue);

/// <summary>
/// Every Jira issue (Epics included) has at most one Discord thread: normally a post in the project's
/// #jira forum, or an existing thread linked with /track. The thread's embed is edited in place after
/// every Swarm write and every Jira webhook. Forum posts carry tags for the issue's status and type.
/// All Discord work is serialized by one gate, which also guarantees one thread per issue.
/// </summary>
public sealed partial class IssueThreadService(DatabaseService database, JiraClient jira, IIssueThreadDiscord discord,
    ILogger<IssueThreadService> logger)
{
    public const string ForumName = "jira", ForumType = "jira", LinkedChannelType = "text";
    public const int MaxForumTags = 20, MaxTagName = 20, MaxAppliedTags = 5, MaxThreadName = 100;

    private readonly SemaphoreSlim gate = new(1, 1);

    private sealed record Link(long ProjectId, string Key, string? IssueId, long ThreadRowId, ulong ThreadId,
        ulong? EmbedMessageId, bool InForum, ulong? ForumId, string GuildId);

    private sealed record ProjectRow(long Id, string Key, long ServerId, string GuildId, string? CategoryId,
        string JiraProject);

    /// <summary>Returns the issue's thread, creating its #jira forum post when it has none.</summary>
    public async Task<IssueThreadInfo> EnsureForumPostAsync(long projectId, JiraItem item, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            var project = await LoadProjectAsync(connection, projectId, ct)
                ?? throw new WorkspaceException("project_unavailable_or_not_allowed");
            return await EnsureForumPostCoreAsync(connection, project, item, ct);
        }
        catch (Exception error) when (error is not WorkspaceException and not OperationCanceledException)
        {
            logger.LogWarning(error, "Could not create or refresh the Discord thread for {Key}.", item.Key);
            throw new WorkspaceException("discord_unavailable", "the Discord thread could not be created; try again");
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Publishes new issues and refreshes tracked edits. A Discord failure must never turn a
    /// successful Jira write into a failed tool call that could be retried as a second issue.
    /// </summary>
    public async Task AfterWriteAsync(long projectId, JiraItem item, bool created, CancellationToken ct)
    {
        try
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var connection = await OpenAsync(ct);
                if (created)
                {
                    var project = await LoadProjectAsync(connection, projectId, ct);
                    if (project is not null && item.Key.StartsWith(project.JiraProject + "-", StringComparison.Ordinal))
                        await PublishNewIssueAsync(connection, project, item, ct);
                    return;
                }
                var link = (await FindLinksAsync(connection, "it.ProjectID=$project AND it.JiraIssueKey=$key", ct,
                    ("$project", projectId), ("$key", item.Key))).FirstOrDefault();
                if (link is not null) await RefreshAsync(connection, link, item, deleted: false, ct);
            }
            finally { gate.Release(); }
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Jira write to {Key} succeeded but its Discord embed was not updated.", item.Key);
        }
    }

    /// <summary>/track KEY, run by <paramref name="userId"/> in <paramref name="channelId"/>.</summary>
    public async Task<TrackReply> TrackAsync(ulong guildId, ulong channelId, ulong userId, string rawKey,
        CancellationToken ct)
    {
        string key = rawKey.Trim().ToUpperInvariant();
        if (!JiraTracker.IssueKeyRegex().IsMatch(key))
            return new($"`{Escape(rawKey)}` is not a Jira issue key such as `PROJ-12`.", true);
        string prefix = key[..key.LastIndexOf('-')];

        await using var connection = await OpenAsync(ct);
        var here = await discord.GetChannelAsync(channelId, ct);
        if (here is null || here.GuildId != guildId) return new("I can't see this channel.", true);
        bool inThread = here.Kind == IssueChannelKind.Thread;
        ulong owningChannel = inThread ? here.ParentId ?? 0 : here.Id;

        var candidates = new List<(ProjectRow Project, bool OwnsChannel)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.ID, p.Key, p.ServerID, s.DiscordGuildID, p.DiscordCategoryID, p.JiraProjectKey,
                       EXISTS(SELECT 1 FROM Channel c WHERE c.ProjectID=p.ID AND c.DiscordChannelID IN ($here, $parent))
                FROM Project p JOIN Server s ON s.ID=p.ServerID
                WHERE s.DiscordGuildID=$guild AND p.JiraProjectKey=$jira ORDER BY p.ID;
                """;
            command.Parameters.AddWithValue("$here", channelId.ToString());
            command.Parameters.AddWithValue("$parent", owningChannel.ToString());
            command.Parameters.AddWithValue("$guild", guildId.ToString());
            command.Parameters.AddWithValue("$jira", prefix);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                candidates.Add((ReadProject(reader), reader.GetInt64(6) == 1));
        }
        if (candidates.Count == 0)
            return new($"No Swarm project in this server is linked to Jira project `{prefix}`. " +
                $"Link one with `/setup-project jira-project:{prefix}`.", true);
        var owners = candidates.Where(c => c.OwnsChannel).ToList();
        if (candidates.Count > 1 && owners.Count != 1)
            return new($"`{prefix}` is linked to several Swarm projects here (" +
                string.Join(", ", candidates.Select(c => $"`{c.Project.Key}`")) +
                "). Run /track in a channel of the project you mean.", true);
        var project = candidates.Count == 1 ? candidates[0].Project : owners[0].Project;

        if (!await IsMemberAsync(connection, project.ServerId, userId, ct))
            return new($"You're not an active member of project `{project.Key}`.", true);
        if (!jira.IsConfigured) return new("Jira isn't configured on this Swarm backend.", true);

        JiraItem item;
        try
        {
            var issue = await jira.GetIssueAsync(key, ct);
            if (!JiraTracker.InProject(issue, project.JiraProject)) throw new WorkspaceException("item_not_found");
            item = JiraTracker.ToItem(jira, issue, full: true);
        }
        catch (WorkspaceException error) when (error.Code == "item_not_found")
        {
            return new($"`{key}` was not found in Jira project `{project.JiraProject}`.", true);
        }
        catch (WorkspaceException error)
        {
            return new($"Jira didn't answer: `{error.Code}`.", true);
        }

        await gate.WaitAsync(ct);
        try
        {
            if (!inThread)
            {
                var post = await EnsureForumPostCoreAsync(connection, project, item, ct);
                return new(post.Created
                    ? $"Created the Jira post for **{Escape(key)}**: {post.Url}"
                    : $"**{Escape(key)}** already has a thread: {post.Url}", false);
            }

            var linkedHere = (await FindLinksAsync(connection, "t.DiscordThreadID=$thread", ct,
                ("$thread", here.Id.ToString()))).FirstOrDefault();
            if (linkedHere is not null)
            {
                if (linkedHere.ProjectId != project.Id || linkedHere.Key != item.Key)
                    return new($"This thread already tracks `{linkedHere.Key}`.", true);
                await RefreshAsync(connection, linkedHere, item, deleted: false, ct);
                return new($"This thread already tracks **{Escape(key)}**; its embed is refreshed.", false);
            }
            var existing = (await FindLinksAsync(connection, "it.ProjectID=$project AND it.JiraIssueKey=$key", ct,
                ("$project", project.Id), ("$key", item.Key))).FirstOrDefault();
            if (existing is not null && await RefreshAsync(connection, existing, item, deleted: false, ct))
                return new($"**{Escape(key)}** already has a thread: {ThreadUrl(existing.GuildId, existing.ThreadId)}", false);

            var parent = here.ParentId is ulong parentId ? await discord.GetChannelAsync(parentId, ct) : null;
            long channelRow = await EnsureChannelRowAsync(connection, project.Id, owningChannel,
                parent?.Name ?? "", ct);
            ulong messageId = await discord.SendEmbedAsync(here.Id, IssueEmbed.From(item), ct);
            try { await discord.PinAsync(here.Id, messageId, ct); }
            catch (Exception error) { logger.LogInformation(error, "Could not pin the {Key} embed.", item.Key); }
            await InsertLinkAsync(connection, project.Id, channelRow, here.Id, messageId, item, ct);
            if (await ChannelTypeAsync(connection, channelRow, ct) == ForumType)
                await SyncForumPostAsync(owningChannel, here.Id, item, ct);
            return new($"Now tracking **{Escape(key)}** in this thread.", false);
        }
        finally { gate.Release(); }
    }

    /// <summary>Applies one verified Jira webhook delivery. Called from the background queue.</summary>
    public async Task HandleWebhookAsync(JiraWebhookEvent delivery, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            await using var connection = await OpenAsync(ct);
            bool created = delivery.Event == "jira:issue_created";
            List<Link> links = created ? [] : await FindLinksAsync(connection,
                "(it.JiraIssueID=$id OR it.JiraIssueKey=$key)", ct,
                ("$id", delivery.IssueId ?? ""), ("$key", delivery.IssueKey ?? ""));
            if (!created && links.Count == 0) return;

            if (delivery.Event == "jira:issue_deleted")
            {
                var deleted = delivery.Issue is { } payload && payload.TryGetProperty("fields", out _)
                    ? JiraTracker.ToItem(jira, payload, full: false)
                    : new JiraItem(delivery.IssueKey ?? links[0].Key, "", "", "", "", [], null, null, null, null, null, "");
                foreach (var link in links)
                {
                    await ExecuteAsync(connection, "UPDATE IssueThread SET DeletedInJiraAt=$now WHERE ThreadID=$thread;",
                        ct, ("$now", Now()), ("$thread", link.ThreadRowId));
                    await RefreshAsync(connection, link, deleted with { Key = link.Key }, deleted: true, ct);
                }
                return;
            }

            JsonElement issue;
            try { issue = await jira.GetIssueAsync(delivery.IssueId ?? delivery.IssueKey!, ct); }
            catch (WorkspaceException error) when (error.Code == "item_not_found")
            {
                logger.LogInformation("Jira webhook for {Key}: the issue is gone; waiting for its delete event.",
                    delivery.IssueKey);
                return;
            }
            var item = JiraTracker.ToItem(jira, issue, full: true);
            if (created)
            {
                // Route by Jira's current project, never by a stale delivery snapshot.
                if (!JiraTracker.IssueKeyRegex().IsMatch(item.Key)) return;
                string projectKey = item.Key[..item.Key.IndexOf('-')];
                if (!JiraTracker.InProject(issue, projectKey)) return;
                var projects = new List<ProjectRow>();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT p.ID, p.Key, p.ServerID, s.DiscordGuildID, p.DiscordCategoryID, p.JiraProjectKey
                    FROM Project p JOIN Server s ON s.ID=p.ServerID WHERE p.JiraProjectKey=$key;
                    """;
                command.Parameters.AddWithValue("$key", projectKey);
                await using (var reader = await command.ExecuteReaderAsync(ct))
                    while (await reader.ReadAsync(ct)) projects.Add(ReadProject(reader));
                foreach (var project in projects)
                    await PublishNewIssueAsync(connection, project, item, ct);
                return;
            }
            foreach (var link in links)
            {
                // Issues keep their id when they move or are renamed; follow the new key.
                await ExecuteAsync(connection, """
                    UPDATE IssueThread SET JiraIssueKey=$key, JiraIssueID=COALESCE($id, JiraIssueID), DeletedInJiraAt=NULL
                    WHERE ThreadID=$thread;
                    """, ct, ("$key", item.Key), ("$id", item.JiraId), ("$thread", link.ThreadRowId));
                await RefreshAsync(connection, link with { Key = item.Key }, item, deleted: false, ct);
            }
        }
        finally { gate.Release(); }
    }

    // Both the tool and the webhook hold gate. A duplicate create must not overwrite a newer
    // edit, replace a manually tracked thread, or create a second post after a Jira rename.
    private async Task PublishNewIssueAsync(SqliteConnection connection, ProjectRow project, JiraItem item, CancellationToken ct)
    {
        if (await ScalarAsync(connection, """
            SELECT COUNT(*) FROM IssueThread WHERE ProjectID=$project AND (JiraIssueKey=$key OR JiraIssueID=$id);
            """, ct, ("$project", project.Id), ("$key", item.Key), ("$id", item.JiraId ?? "")) != 0) return;
        try { await CreateForumPostAsync(connection, project, item, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not publish {Key} in project {Project}. Use /track to retry.", item.Key, project.Key);
        }
    }

    private async Task<IssueThreadInfo> EnsureForumPostCoreAsync(SqliteConnection connection, ProjectRow project,
        JiraItem item, CancellationToken ct)
    {
        var link = (await FindLinksAsync(connection, "it.ProjectID=$project AND it.JiraIssueKey=$key", ct,
            ("$project", project.Id), ("$key", item.Key))).FirstOrDefault();
        if (link is not null && await RefreshAsync(connection, link, item, deleted: false, ct))
            return new(item.Key, link.ThreadId.ToString(), link.GuildId, ThreadUrl(link.GuildId, link.ThreadId),
                Created: false, ForumPost: link.InForum);

        return await CreateForumPostAsync(connection, project, item, ct);
    }

    private async Task<IssueThreadInfo> CreateForumPostAsync(SqliteConnection connection, ProjectRow project,
        JiraItem item, CancellationToken ct)
    {
        var (forumRow, forumId) = await EnsureForumAsync(connection, project, ct);
        var tags = await TagsForAsync(forumId, item, ct);
        var (threadId, messageId) = await discord.CreateForumPostAsync(forumId, PostName(item),
            IssueEmbed.From(item), tags, ct);
        // Once Discord has accepted the post, finish persisting the link even if the caller disconnects.
        await InsertLinkAsync(connection, project.Id, forumRow, threadId, messageId, item, CancellationToken.None);
        return new(item.Key, threadId.ToString(), project.GuildId, ThreadUrl(project.GuildId, threadId),
            Created: true, ForumPost: true);
    }

    /// <summary>
    /// Edits the embed in place; reposts it only when its message is gone. Returns false (and drops the
    /// link) when the thread itself no longer exists, so a new one can be created.
    /// </summary>
    private async Task<bool> RefreshAsync(SqliteConnection connection, Link link, JiraItem item, bool deleted,
        CancellationToken ct, bool syncPost = true)
    {
        // Every render merges in the agent field, so webhook and tool refreshes keep it.
        var embed = IssueEmbed.From(item, deleted, await AgentFieldAsync(connection, link.ThreadRowId, ct));
        Remember(link.ThreadRowId, item, deleted);
        ulong? messageId = link.EmbedMessageId;
        if (messageId is ulong existing)
        {
            switch (await discord.EditEmbedAsync(link.ThreadId, existing, embed, ct))
            {
                case EmbedEditResult.ChannelMissing:
                    await UnlinkAsync(connection, link, ct);
                    return false;
                case EmbedEditResult.MessageMissing:
                    messageId = null;
                    break;
            }
        }
        if (messageId is null)
        {
            if (await discord.GetChannelAsync(link.ThreadId, ct) is null)
            {
                await UnlinkAsync(connection, link, ct);
                return false;
            }
            ulong posted = await discord.SendEmbedAsync(link.ThreadId, embed, ct);
            if (!link.InForum)
            {
                try { await discord.PinAsync(link.ThreadId, posted, ct); }
                catch (Exception error) { logger.LogInformation(error, "Could not pin the {Key} embed.", link.Key); }
            }
            await ExecuteAsync(connection, "UPDATE IssueThread SET EmbedMessageID=$message WHERE ThreadID=$thread;",
                ct, ("$message", posted.ToString()), ("$thread", link.ThreadRowId));
        }
        if (item.JiraId is { } id && id != link.IssueId)
            await ExecuteAsync(connection, "UPDATE IssueThread SET JiraIssueID=$id WHERE ThreadID=$thread;",
                ct, ("$id", id), ("$thread", link.ThreadRowId));
        // The stored title is the fallback prompt context when Jira does not answer, so it follows renames.
        if (!deleted)
            await ExecuteAsync(connection, "UPDATE Thread SET Title=$title WHERE ID=$thread AND Title<>$title;",
                ct, ("$title", PostName(item)), ("$thread", link.ThreadRowId));
        if (syncPost && link.InForum && !deleted && link.ForumId is ulong forumId)
            await SyncForumPostAsync(forumId, link.ThreadId, item, ct);
        return true;
    }

    /// <summary>Keeps a forum post's title and status/type tags in step with Jira.</summary>
    private async Task SyncForumPostAsync(ulong forumId, ulong threadId, JiraItem item, CancellationToken ct)
    {
        var post = await discord.GetChannelAsync(threadId, ct);
        if (post is null) return;
        var tags = await TagsForAsync(forumId, item, ct);
        string name = PostName(item);
        bool sameTags = (post.AppliedTags ?? []).OrderBy(t => t).SequenceEqual(tags.OrderBy(t => t));
        // Discord rate-limits thread renames hard, so only changed values are sent.
        if (name != post.Name || !sameTags)
            await discord.ModifyThreadAsync(threadId, name != post.Name ? name : null, sameTags ? null : tags, ct);
    }

    /// <summary>
    /// Tag ids for the issue's status and type, creating missing tags. Discord allows 20 tags per forum,
    /// 20-character names and 5 applied tags; past those limits the tag is skipped and logged.
    /// </summary>
    private async Task<IReadOnlyList<ulong>> TagsForAsync(ulong forumId, JiraItem item, CancellationToken ct)
    {
        var wanted = new[] { item.Status, item.Type }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => TagName(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0) return [];
        var available = await discord.GetForumTagsAsync(forumId, ct);
        var missing = wanted.Where(name => !available.Any(tag => tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count > 0)
        {
            int room = Math.Max(0, MaxForumTags - available.Count);
            if (missing.Count > room)
                logger.LogWarning("The #jira forum has {Count} of {Max} tags; not creating: {Tags}.",
                    available.Count, MaxForumTags, string.Join(", ", missing.Skip(room)));
            if (room > 0) available = await discord.AddForumTagsAsync(forumId, missing.Take(room).ToList(), ct);
        }
        return wanted
            .Select(name => available.FirstOrDefault(tag => tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            .Where(tag => tag is not null)
            .Select(tag => tag!.Id)
            .Take(MaxAppliedTags)
            .ToList();
    }

    private async Task<(long Row, ulong ForumId)> EnsureForumAsync(SqliteConnection connection, ProjectRow project,
        CancellationToken ct)
    {
        long? row = null;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ID, DiscordChannelID FROM Channel WHERE ProjectID=$project AND Type=$type ORDER BY ID LIMIT 1;";
            command.Parameters.AddWithValue("$project", project.Id);
            command.Parameters.AddWithValue("$type", ForumType);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                row = reader.GetInt64(0);
                if (reader[1] is string saved && ulong.TryParse(saved, out var forumId) &&
                    await discord.GetChannelAsync(forumId, ct) is { Kind: IssueChannelKind.Forum })
                    return (row.Value, forumId);
            }
        }
        if (!ulong.TryParse(project.CategoryId, out var categoryId) || !ulong.TryParse(project.GuildId, out var guildId))
            throw new WorkspaceException("jira_forum_unavailable",
                $"project {project.Key} has no #jira forum and no saved Discord category; run /setup-project again");
        ulong created = await discord.CreateForumAsync(guildId, categoryId, ForumName, ct);
        if (row is long existingRow)
            await ExecuteAsync(connection, "UPDATE Channel SET DiscordChannelID=$channel WHERE ID=$id;", ct,
                ("$channel", created.ToString()), ("$id", existingRow));
        else
            row = await ScalarAsync(connection, """
                INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type) VALUES ($project, $channel, $name, $type);
                SELECT last_insert_rowid();
                """, ct, ("$project", project.Id), ("$channel", created.ToString()), ("$name", ForumName),
                ("$type", ForumType));
        return (row!.Value, created);
    }

    /// <summary>A thread's Channel row; a channel no project registered yet is registered to this one.</summary>
    private static async Task<long> EnsureChannelRowAsync(SqliteConnection connection, long projectId, ulong channelId,
        string name, CancellationToken ct)
    {
        await ExecuteAsync(connection, """
            INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type) VALUES ($project, $channel, $name, $type)
            ON CONFLICT(DiscordChannelID) DO NOTHING;
            """, ct, ("$project", projectId), ("$channel", channelId.ToString()), ("$name", name),
            ("$type", LinkedChannelType));
        return await ScalarAsync(connection, "SELECT ID FROM Channel WHERE DiscordChannelID=$channel;", ct,
            ("$channel", channelId.ToString()));
    }

    private static async Task InsertLinkAsync(SqliteConnection connection, long projectId, long channelRow,
        ulong threadId, ulong messageId, JiraItem item, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction();
        string now = Now();
        await DatabaseQueries.ExecuteAsync(connection, transaction, """
            INSERT INTO Thread (ChannelID, DiscordThreadID, Title, CreatedAt) VALUES ($channel, $thread, $title, $now)
            ON CONFLICT(DiscordThreadID) DO UPDATE SET Title=excluded.Title, DeletedAt=NULL;
            """, ct, ("$channel", channelRow), ("$thread", threadId.ToString()), ("$title", PostName(item)),
            ("$now", now));
        long threadRow = await DatabaseQueries.ScalarLongAsync(connection, transaction,
            "SELECT ID FROM Thread WHERE DiscordThreadID=$thread;", ct, ("$thread", threadId.ToString()));
        await DatabaseQueries.ExecuteAsync(connection, transaction, """
            INSERT INTO IssueThread (ProjectID, JiraIssueKey, JiraIssueID, ThreadID, EmbedMessageID, CreatedAt)
            VALUES ($project, $key, $id, $thread, $message, $now);
            """, ct, ("$project", projectId), ("$key", item.Key), ("$id", item.JiraId), ("$thread", threadRow),
            ("$message", messageId.ToString()), ("$now", now));
        transaction.Commit();
    }

    private static Task UnlinkAsync(SqliteConnection connection, Link link, CancellationToken ct) =>
        ExecuteAsync(connection, """
            DELETE FROM IssueThread WHERE ThreadID=$thread;
            UPDATE Thread SET DeletedAt=COALESCE(DeletedAt, $now) WHERE ID=$thread;
            """, ct, ("$thread", link.ThreadRowId), ("$now", Now()));

    private static async Task<List<Link>> FindLinksAsync(SqliteConnection connection, string where, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT it.ProjectID, it.JiraIssueKey, it.JiraIssueID, t.ID, t.DiscordThreadID, it.EmbedMessageID,
                   c.Type, c.DiscordChannelID, s.DiscordGuildID
            FROM IssueThread it
            JOIN Thread t ON t.ID=it.ThreadID
            JOIN Channel c ON c.ID=t.ChannelID
            JOIN Project p ON p.ID=it.ProjectID
            JOIN Server s ON s.ID=p.ServerID
            WHERE {where};
            """;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var links = new List<Link>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!ulong.TryParse(reader[4] as string, out var threadId)) continue;
            ulong? Id(int column) => ulong.TryParse(reader[column] as string, out var id) ? id : null;
            bool forum = reader[6] as string == ForumType;
            links.Add(new Link(reader.GetInt64(0), reader.GetString(1), reader[2] as string, reader.GetInt64(3),
                threadId, Id(5), forum, forum ? Id(7) : null, reader[8] as string ?? ""));
        }
        return links;
    }

    private static async Task<ProjectRow?> LoadProjectAsync(SqliteConnection connection, long projectId,
        CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.ID, p.Key, p.ServerID, s.DiscordGuildID, p.DiscordCategoryID, p.JiraProjectKey
            FROM Project p JOIN Server s ON s.ID=p.ServerID WHERE p.ID=$id;
            """;
        command.Parameters.AddWithValue("$id", projectId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadProject(reader) : null;
    }

    private static ProjectRow ReadProject(SqliteDataReader reader) => new(reader.GetInt64(0), reader.GetString(1),
        reader.GetInt64(2), reader.GetString(3), reader[4] as string, reader[5] as string ?? "");

    private static async Task<bool> IsMemberAsync(SqliteConnection connection, long serverId, ulong userId,
        CancellationToken ct) =>
        await ScalarAsync(connection, """
            SELECT COUNT(*) FROM Member m JOIN "User" u ON u.ID=m.UserID
            WHERE m.ServerID=$server AND u.DiscordUserID=$user AND m.LeftAt IS NULL;
            """, ct, ("$server", serverId), ("$user", userId.ToString())) > 0;

    private static async Task<string?> ChannelTypeAsync(SqliteConnection connection, long channelRow,
        CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Type FROM Channel WHERE ID=$id;";
        command.Parameters.AddWithValue("$id", channelRow);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        return connection;
    }

    private static Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters) =>
        DatabaseQueries.ExecuteAsync(connection, null, sql, ct, parameters);

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }

    public static string PostName(JiraItem item) => IssueEmbed.Clip($"{item.Key}: {item.Summary}", MaxThreadName);
    public static string TagName(string name) => IssueEmbed.Clip(name.Trim(), MaxTagName);
    public static string ThreadUrl(string guildId, ulong threadId) => $"https://discord.com/channels/{guildId}/{threadId}";
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static string Escape(string text) => text.Replace("`", "'").Replace("*", "\\*").Replace("_", "\\_");
}
