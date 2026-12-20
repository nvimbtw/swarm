using Microsoft.Data.Sqlite;
using NetCord;
using NetCord.Gateway;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Db;

namespace DiscordBot.Commands;

public sealed class CleanProject(DatabaseService database, RestClient rest, ILogger<CleanProject> logger)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    private enum CategoryOutcome { Deleted, AlreadyMissing, KeptForOtherChannels, NotInServer, Failed }

    [SlashCommand("clean-project", "Delete the channels Swarm created for a project, then its category")]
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

<<<<<<< Updated upstream
        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        string reply;
        try
        {
            reply = await CleanAsync(Context.Guild, ProjectKey);
        }
        catch (Exception error)
        {
            logger.LogError(error, "/clean-project failed for {ProjectKey}.", ProjectKey);
            reply = $"Cleaning `{ProjectKey}` failed partway; channels deleted so far were recorded. " +
                "Run the command again to finish.";
        }
        await ModifyResponseAsync(message => message.Content = reply);
    }

    private async Task<string> CleanAsync(Guild guild, string projectKey)
    {
        if (!await ProjectCommandAuthorization.IsAuthorizedAsync(rest, guild.Id, guild.OwnerId, Context.User.Id,
            default))
            return "You need Manage Channels permission or the Owner/Admin role to clean a project.";
=======
        if (!await ProjectCommandAuthorization.IsAuthorizedAsync(rest, Context.Guild.Id,
            Context.Guild.OwnerId, Context.User.Id, default))
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = "You need Manage Channels permission or the Owner/Admin role to clean a project.",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage());
>>>>>>> Stashed changes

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
            project.Parameters.AddWithValue("$key", projectKey);
            project.Parameters.AddWithValue("$guild", guild.Id.ToString());
            await using var reader = await project.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return $"Project `{projectKey}` was not found in this server.";
            projectId = reader.GetInt64(0);
            categoryValue = reader[1] is DBNull ? null : (string)reader[1];
        }

        if (!ulong.TryParse(categoryValue, out var categoryId))
            return $"Project `{projectKey}` has no Discord category saved.";

<<<<<<< Updated upstream
        // Only channels Swarm saved for this project are deleted; channels people added by hand stay.
        var savedChannels = new Dictionary<ulong, long>();
=======
        var channelRows = new Dictionary<ulong, long?>();
>>>>>>> Stashed changes
        using (var channels = connection.CreateCommand())
        {
            channels.CommandText = """
                SELECT ID, DiscordChannelID FROM Channel
                WHERE ProjectID=$project AND DiscordChannelID IS NOT NULL;
                """;
            channels.Parameters.AddWithValue("$project", projectId);
            await using var reader = await channels.ExecuteReaderAsync();
            while (await reader.ReadAsync())
<<<<<<< Updated upstream
                if (ulong.TryParse((string)reader[1], out var channelId))
                    savedChannels[channelId] = reader.GetInt64(0);
        }

        int deletedChannels = 0, skippedChannels = 0, failedChannels = 0;
        var goneChannelRows = new List<long>();
        var goneChannelIds = new HashSet<ulong>();
        CategoryOutcome category = CategoryOutcome.Failed;
        try
        {
            foreach (var (channelId, rowId) in savedChannels)
            {
                try
                {
                    Channel channel;
                    try
                    {
                        channel = await rest.GetChannelAsync(channelId);
                    }
                    catch (RestException error) when ((int)error.StatusCode == 404)
                    {
                        goneChannelRows.Add(rowId);
                        goneChannelIds.Add(channelId);
                        continue;
                    }

                    if (channel is not IGuildChannel guildChannel || guildChannel.GuildId != guild.Id ||
                        GetParentId(guildChannel) != categoryId || channel is GuildThread or CategoryGuildChannel)
                    {
                        skippedChannels++;
                        continue;
                    }

                    await rest.DeleteChannelAsync(channelId);
                    goneChannelRows.Add(rowId);
                    goneChannelIds.Add(channelId);
                    deletedChannels++;
                }
                catch (RestException error)
                {
                    failedChannels++;
                    logger.LogWarning(error, "/clean-project could not delete channel {ChannelId}.", channelId);
                }
            }

            category = await DeleteCategoryAsync(guild, categoryId, goneChannelIds);
        }
        finally
        {
            // Record what is already gone in Discord even when a later step failed.
            await RecordCleanupAsync(connection, projectId, goneChannelRows,
                category is CategoryOutcome.Deleted or CategoryOutcome.AlreadyMissing);
        }

        string categoryResult = category switch
        {
            CategoryOutcome.Deleted => "Deleted the project category.",
            CategoryOutcome.AlreadyMissing => "The project category was already gone.",
            CategoryOutcome.KeptForOtherChannels =>
                "Kept the project category because it still holds channels Swarm did not create.",
            CategoryOutcome.NotInServer => "The saved category is not a category in this server, so it was left alone.",
            _ => "Could not delete the project category; run the command again to retry."
        };
        string result = $"Deleted {deletedChannels} Swarm channel(s) for `{projectKey}`. {categoryResult}";
        if (skippedChannels > 0)
            result += $" Skipped {skippedChannels} saved channel(s) that were moved out of the project category.";
        if (failedChannels > 0)
            result += $" {failedChannels} channel(s) could not be deleted; run the command again to retry.";
        return result;
    }

    private async Task<CategoryOutcome> DeleteCategoryAsync(Guild guild, ulong categoryId,
        IReadOnlySet<ulong> goneChannelIds)
    {
        try
        {
            var channel = await rest.GetChannelAsync(categoryId);
            if (channel is not CategoryGuildChannel category || category.GuildId != guild.Id)
                return CategoryOutcome.NotInServer;

            // Deleting a category would leave its remaining channels uncategorised, so keep it.
            if (guild.Channels.Values.Any(other => GetParentId(other) == categoryId && !goneChannelIds.Contains(other.Id)))
                return CategoryOutcome.KeptForOtherChannels;

            await category.DeleteAsync(null, default);
            return CategoryOutcome.Deleted;
        }
        catch (RestException error) when ((int)error.StatusCode == 404)
        {
            return CategoryOutcome.AlreadyMissing;
        }
        catch (RestException error)
        {
            logger.LogWarning(error, "/clean-project could not delete category {CategoryId}.", categoryId);
            return CategoryOutcome.Failed;
        }
    }

    private static async Task RecordCleanupAsync(SqliteConnection connection, long projectId,
        IReadOnlyList<long> goneChannelRows, bool categoryGone)
    {
        using var transaction = connection.BeginTransaction();
        foreach (long channelRowId in goneChannelRows)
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

        if (categoryGone)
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
=======
            {
                if (!ulong.TryParse((string)reader[1], out var channelId))
                    throw new InvalidOperationException("A saved Discord channel ID is invalid.");
                channelRows[channelId] = reader.GetInt64(0);
            }
        }

        foreach (var channel in Context.Guild.Channels.Values.OfType<TextGuildChannel>())
        {
            if (channel.GuildId == Context.Guild.Id && channel.ParentId == categoryId)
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

            if (channel is not TextGuildChannel textChannel || textChannel.GuildId != Context.Guild.Id ||
                textChannel.ParentId != categoryId)
            {
                skippedChannels++;
                continue;
            }

            await textChannel.DeleteAsync(null, default);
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
                    UPDATE Initiative SET ThreadID=NULL
                    WHERE ThreadID IN (SELECT ID FROM Thread WHERE ChannelID=$channel);
                    UPDATE WorkItem SET ThreadID=NULL
                    WHERE ThreadID IN (SELECT ID FROM Thread WHERE ChannelID=$channel);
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
                cleanup.CommandText = "UPDATE Project SET DiscordCategoryID=NULL WHERE ID=$project;";
                cleanup.Parameters.AddWithValue("$project", projectId);
                await cleanup.ExecuteNonQueryAsync();
            }
            transaction.Commit();
        }

        string categoryResult = categoryDeleted ? "and its category" : "(category was already missing)";
        await ModifyResponseAsync(message =>
            message.Content = $"Deleted {deletedChannels} channel(s) {categoryResult} for `{ProjectKey}`. " +
                $"Skipped {skippedChannels} channel(s) that were no longer under the project category.");
>>>>>>> Stashed changes
    }

    private static ulong? GetParentId(IGuildChannel channel) => channel switch
    {
        TextGuildChannel text => text.ParentId,
        ForumGuildChannel forum => forum.ParentId,
        IVoiceGuildChannel voice => voice.ParentId,
        _ => null
    };
}
