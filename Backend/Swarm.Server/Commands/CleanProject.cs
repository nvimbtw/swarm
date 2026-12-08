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

        await RespondAsync(InteractionCallback.DeferredMessage());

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

        var channelIds = new List<ulong>();
        using (var channels = connection.CreateCommand())
        {
            channels.CommandText = """
                SELECT DiscordChannelID FROM Channel
                WHERE ProjectID=$project AND DiscordChannelID IS NOT NULL;
                """;
            channels.Parameters.AddWithValue("$project", projectId);
            await using var reader = await channels.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!ulong.TryParse((string)reader[0], out var channelId))
                    throw new InvalidOperationException("A saved Discord channel ID is invalid.");
                channelIds.Add(channelId);
            }
        }

        int deletedChannels = 0;
        int skippedChannels = 0;
        foreach (var channelId in channelIds)
        {
            Channel channel;
            try
            {
                channel = await rest.GetChannelAsync(channelId);
            }
            catch (RestException error) when ((int)error.StatusCode == 404)
            {
                continue;
            }

            // The #jira forum is not a text channel; deleting it deletes its issue posts too.
            ulong? parentId = channel switch
            {
                TextGuildChannel text => text.ParentId,
                ForumGuildChannel forum => forum.ParentId,
                _ => null
            };
            if (parentId != categoryId)
            {
                skippedChannels++;
                continue;
            }

            await rest.DeleteChannelAsync(channelId);
            deletedChannels++;
        }

        bool deletedCategory = false;
        try
        {
            if (await rest.GetChannelAsync(categoryId) is CategoryGuildChannel category)
            {
                await category.DeleteAsync(null, default);
                deletedCategory = true;
            }
        }
        catch (RestException error) when ((int)error.StatusCode == 404)
        {
        }

        using (var transaction = connection.BeginTransaction())
        using (var cleanup = connection.CreateCommand())
        {
            cleanup.Transaction = transaction;
            cleanup.CommandText = """
                DELETE FROM IssueThread WHERE ProjectID=$project;
                UPDATE Document SET ThreadID=NULL WHERE ProjectID=$project;
                UPDATE Thread SET DeletedAt=COALESCE(DeletedAt, $now)
                WHERE ChannelID IN (SELECT ID FROM Channel WHERE ProjectID=$project);
                UPDATE Channel SET DiscordChannelID=NULL WHERE ProjectID=$project;
                UPDATE Project SET DiscordCategoryID=NULL WHERE ID=$project;
                """;
            cleanup.Parameters.AddWithValue("$project", projectId);
            cleanup.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await cleanup.ExecuteNonQueryAsync();
            transaction.Commit();
        }

        string categoryResult = deletedCategory ? "and its category" : "(category was already missing)";
        await ModifyResponseAsync(message =>
            message.Content = $"Deleted {deletedChannels} channel(s) {categoryResult} for `{ProjectKey}`. " +
                $"Skipped {skippedChannels} channel(s) that were no longer under the project category.");
    }
}
