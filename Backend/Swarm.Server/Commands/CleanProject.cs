using Microsoft.Data.Sqlite;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Db;

namespace DiscordBot.Commands;

public sealed class CleanProject(DatabaseService database, RestClient rest)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("clean-project", "Delete a project's channels and category")]
    public async Task Execute(string ProjectKey)
    {
        if (Context.Guild is null)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = "This command can only be used inside a server.",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        if (!await ProjectCommandAuthorization.IsAuthorizedAsync(rest, Context.Guild.Id,
            Context.Guild.OwnerId, Context.User.Id, default))
        {
            await ModifyResponseAsync(message =>
                message.Content = "You need Manage Channels permission or the Owner/Admin role to clean a project.");
            return;
        }

        await using var connection = database.CreateConnection();
        await connection.OpenAsync();

        long projectId;
        string? categoryValue;
        using (var project = connection.CreateCommand())
        {
            project.CommandText = """
                SELECT p.ID, p.DiscordCategoryID
                FROM Project p
                JOIN Server s ON s.ID=p.ServerID
                WHERE p.Key=$key AND s.DiscordGuildID=$guild;
                """;
            project.Parameters.AddWithValue("$key", ProjectKey);
            project.Parameters.AddWithValue("$guild", Context.Guild.Id.ToString());
            await using var reader = await project.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                await ModifyResponseAsync(message =>
                    message.Content = $"Project `{ProjectKey}` was not found in this server.");
                return;
            }

            projectId = reader.GetInt64(0);
            categoryValue = reader[1] is DBNull ? null : (string)reader[1];
        }

        if (!ulong.TryParse(categoryValue, out var categoryId))
        {
            await ModifyResponseAsync(message =>
                message.Content = $"Project `{ProjectKey}` has no Discord category saved.");
            return;
        }

        var channelRows = new Dictionary<ulong, long?>();
        using (var channels = connection.CreateCommand())
        {
            channels.CommandText = """
                SELECT ID, DiscordChannelID FROM Channel
                WHERE ProjectID=$project AND DiscordChannelID IS NOT NULL;
                """;
            channels.Parameters.AddWithValue("$project", projectId);
            await using var reader = await channels.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!ulong.TryParse((string)reader[1], out var channelId))
                    throw new InvalidOperationException("A saved Discord channel ID is invalid.");
                channelRows[channelId] = reader.GetInt64(0);
            }
        }

        foreach (var channel in Context.Guild.Channels.Values)
        {
            if (GetParentId(channel) == categoryId)
                channelRows.TryAdd(channel.Id, null);
        }

        int deletedChannels = 0;
        int skippedChannels = 0;
        var deletedChannelRows = new List<long>();
        foreach (var (channelId, rowId) in channelRows)
        {
            Channel channel;
            try
            {
                channel = await rest.GetChannelAsync(channelId);
            }
            catch (RestException error) when ((int)error.StatusCode == 404)
            {
                if (rowId is long missingRowId)
                    deletedChannelRows.Add(missingRowId);
                continue;
            }

            if (channel is not IGuildChannel guildChannel || guildChannel.GuildId != Context.Guild.Id ||
                GetParentId(guildChannel) != categoryId || channel is GuildThread or CategoryGuildChannel)
            {
                skippedChannels++;
                continue;
            }

            await rest.DeleteChannelAsync(channelId);
            if (rowId is long deletedRowId)
                deletedChannelRows.Add(deletedRowId);
            deletedChannels++;
        }

        bool categoryDeleted = false;
        try
        {
            var channel = await rest.GetChannelAsync(categoryId);
            if (channel is not CategoryGuildChannel category || category.GuildId != Context.Guild.Id)
                throw new InvalidOperationException("The saved project category does not belong to this server.");

            await category.DeleteAsync(null, default);
            categoryDeleted = true;
        }
        catch (RestException error) when ((int)error.StatusCode == 404)
        {
            categoryDeleted = true;
        }

        using (var transaction = connection.BeginTransaction())
        {
            foreach (long channelRowId in deletedChannelRows)
            {
                using var cleanup = connection.CreateCommand();
                cleanup.Transaction = transaction;
                cleanup.CommandText = """
                    DELETE FROM IssueThread
                    WHERE ProjectID=$project AND ThreadID IN
                        (SELECT ID FROM Thread WHERE ChannelID=$channel);
                    UPDATE Document SET ThreadID=NULL
                    WHERE ThreadID IN (SELECT ID FROM Thread WHERE ChannelID=$channel);
                    UPDATE Thread SET DeletedAt=COALESCE(DeletedAt, $now) WHERE ChannelID=$channel;
                    UPDATE Channel SET DiscordChannelID=NULL WHERE ID=$channel AND ProjectID=$project;
                    """;
                cleanup.Parameters.AddWithValue("$channel", channelRowId);
                cleanup.Parameters.AddWithValue("$project", projectId);
                cleanup.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                await cleanup.ExecuteNonQueryAsync();
            }

            if (categoryDeleted)
            {
                using var cleanup = connection.CreateCommand();
                cleanup.Transaction = transaction;
                cleanup.CommandText = """
                    DELETE FROM IssueThread WHERE ProjectID=$project;
                    UPDATE Project SET DiscordCategoryID=NULL WHERE ID=$project;
                    """;
                cleanup.Parameters.AddWithValue("$project", projectId);
                await cleanup.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }

        string categoryResult = categoryDeleted ? "and its category" : "(category was already missing)";
        await ModifyResponseAsync(message =>
            message.Content = $"Deleted {deletedChannels} channel(s) {categoryResult} for `{ProjectKey}`. " +
                $"Skipped {skippedChannels} channel(s) that were not direct children of the project category.");
    }

    private static ulong? GetParentId(IGuildChannel channel) => channel switch
    {
        TextGuildChannel text => text.ParentId,
        ForumGuildChannel forum => forum.ParentId,
        _ => null
    };
}
