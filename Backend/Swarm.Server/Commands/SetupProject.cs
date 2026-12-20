<<<<<<< Updated upstream
=======

>>>>>>> Stashed changes
using Microsoft.Data.Sqlite;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;

namespace DiscordBot.Commands;

public sealed class SetupProject(DatabaseService database, ILogger<SetupProject> logger)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    public const string UpsertProjectSql = """
        INSERT INTO Project (ServerID, Key, Name, DiscordCategoryID, RepositoryURL, JiraProjectKey)
        VALUES ($server, $key, $name, $category, $repository, $jira)
        ON CONFLICT(Key) DO UPDATE SET
            Name=excluded.Name,
            DiscordCategoryID=COALESCE(excluded.DiscordCategoryID, Project.DiscordCategoryID),
            RepositoryURL=COALESCE(excluded.RepositoryURL, Project.RepositoryURL),
            JiraProjectKey=COALESCE(excluded.JiraProjectKey, Project.JiraProjectKey)
        WHERE Project.ServerID=excluded.ServerID;
        """;

    public static readonly (string Name, string Type, ChannelType DiscordType)[] Channels =
    {
        ("initiatives", "initiatives", ChannelType.TextGuildChannel),
        (IssueThreadService.ForumName, IssueThreadService.ForumType, ChannelType.ForumGuildChannel),
        ("prs", "pr", ChannelType.TextGuildChannel),
        ("docs", "docs", ChannelType.TextGuildChannel),
        ("stats", "stats", ChannelType.TextGuildChannel)
    };

    [SlashCommand("setup-project", "Setup a Discord server for future development")]
    public async Task Execute(string ProjectName, string? ProjectKey = null,
        string? RepositoryUrl = null,
        [SlashCommandParameter(Name = "jira-project", Description = "Jira project key for issues, such as SWARM")]
        string? JiraProject = null)
    {
        if (Context.Guild is null)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = "This command can only be used inside a Discord server.",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

<<<<<<< Updated upstream
        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));

        ulong guildId = Context.Guild.Id;
        if (!await ProjectCommandAuthorization.IsAuthorizedAsync(Context.Client.Rest, guildId,
            Context.Guild.OwnerId, Context.User.Id, default))
        {
            await ModifyResponseAsync(message =>
                message.Content = "You need Manage Channels permission or the Owner/Admin role to set up a project.");
            return;
        }

        string? jiraProjectKey = ProjectProvisioning.NormalizeJiraProjectKey(JiraProject);
        if (JiraProject is not null && jiraProjectKey is null)
        {
            await ModifyResponseAsync(message =>
                message.Content = "`jira-project` must be a Jira project key, such as `SWARM`.");
            return;
        }

=======
        ulong guildId = Context.Guild.Id;
        if (!await ProjectCommandAuthorization.IsAuthorizedAsync(Context.Client.Rest, guildId,
            Context.Guild.OwnerId, Context.User.Id, default))
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = "You need Manage Channels permission or the Owner/Admin role to set up a project.",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage());

>>>>>>> Stashed changes
        string key = string.IsNullOrWhiteSpace(ProjectKey)
            ? ProjectName.Trim().ToLowerInvariant().Replace(' ', '-')
            : ProjectKey.Trim();

        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
<<<<<<< Updated upstream

        long serverId;
=======
        long projectId;
        string? savedCategoryId;
>>>>>>> Stashed changes
        using (var transaction = connection.BeginTransaction())
        {
            await ExecuteDatabase(connection, transaction, """
                INSERT INTO Server (DiscordGuildID, Name) VALUES ($guild, $name)
                ON CONFLICT(DiscordGuildID) DO UPDATE SET Name=excluded.Name;
                """, ("$guild", guildId.ToString()), ("$name", Context.Guild.Name));
<<<<<<< Updated upstream
            serverId = await ScalarDatabase(connection, transaction,
                "SELECT ID FROM Server WHERE DiscordGuildID=$guild;",
                ("$guild", guildId.ToString()));

            await ExecuteDatabase(connection, transaction, UpsertProjectSql,
                ("$server", serverId), ("$key", key), ("$name", ProjectName),
                ("$category", DBNull.Value), ("$repository", RepositoryUrl), ("$jira", jiraProjectKey));

            long? storedServerId = await NullableScalarDatabase(connection, transaction,
                "SELECT ServerID FROM Project WHERE Key=$key;", ("$key", key));
            if (storedServerId is null)
                throw new InvalidOperationException("The project could not be provisioned.");
            if (storedServerId != serverId)
            {
                await transaction.RollbackAsync();
=======
            long serverId = await ScalarDatabase(connection, transaction,
                "SELECT ID FROM Server WHERE DiscordGuildID=$guild;", ("$guild", guildId.ToString()));

            await ExecuteDatabase(connection, transaction, """
                INSERT INTO Project (ServerID, Key, Name, RepositoryURL)
                VALUES ($server, $key, $name, $repository)
                ON CONFLICT(Key) DO NOTHING;
                """, ("$server", serverId), ("$key", key), ("$name", ProjectName),
                ("$repository", RepositoryUrl));

            using var project = connection.CreateCommand();
            project.Transaction = transaction;
            project.CommandText = "SELECT ID, ServerID, DiscordCategoryID FROM Project WHERE Key=$key;";
            project.Parameters.AddWithValue("$key", key);
            await using var reader = await project.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("The project could not be provisioned.");
            projectId = reader.GetInt64(0);
            if (reader.GetInt64(1) != serverId)
            {
                await reader.DisposeAsync();
>>>>>>> Stashed changes
                await ModifyResponseAsync(message =>
                    message.Content = $"Project key `{key}` is already used by another server.");
                return;
            }
<<<<<<< Updated upstream

            await ExecuteDatabase(connection, transaction, """
                UPDATE Project SET Name=$name, RepositoryURL=COALESCE($repository, RepositoryURL),
                    JiraProjectKey=COALESCE($jira, JiraProjectKey)
                WHERE Key=$key AND ServerID=$server;
                """, ("$name", ProjectName), ("$repository", RepositoryUrl),
                ("$jira", jiraProjectKey), ("$key", key), ("$server", serverId));
=======
            savedCategoryId = reader[2] is DBNull ? null : (string)reader[2];
            await reader.DisposeAsync();

            await ExecuteDatabase(connection, transaction, """
                UPDATE Project SET Name=$name, RepositoryURL=COALESCE($repository, RepositoryURL)
                WHERE ID=$project;
                """, ("$name", ProjectName), ("$repository", RepositoryUrl), ("$project", projectId));
>>>>>>> Stashed changes

            long userId = await DatabaseQueries.EnsureUserAsync(connection, transaction,
                Context.User.Id.ToString(), default);
            await ExecuteDatabase(connection, transaction, """
                INSERT INTO Member (UserID, ServerID, DisplayName)
                VALUES ($user, $server, $name)
                ON CONFLICT(UserID, ServerID) DO UPDATE SET
                    DisplayName=excluded.DisplayName, LeftAt=NULL;
                """, ("$user", userId), ("$server", serverId),
                ("$name", Context.User.GlobalName ?? Context.User.Username));
<<<<<<< Updated upstream
            transaction.Commit();
        }

        long projectId;
        string? savedCategoryId;
        using (var project = connection.CreateCommand())
        {
            project.CommandText = """
                SELECT ID, DiscordCategoryID FROM Project
                WHERE Key=$key AND ServerID=$server;
                """;
            project.Parameters.AddWithValue("$key", key);
            project.Parameters.AddWithValue("$server", serverId);
            await using var reader = await project.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("The project could not be loaded after provisioning.");
            projectId = reader.GetInt64(0);
            savedCategoryId = reader[1] is DBNull ? null : (string)reader[1];
        }

        var category = await EnsureCategoryAsync(connection, projectId, guildId, savedCategoryId, ProjectName);
        foreach (var channel in Channels)
            await EnsureChannelAsync(connection, projectId, guildId, category.Id, channel);

=======

            transaction.Commit();
        }

        CategoryGuildChannel category;
        if (ulong.TryParse(savedCategoryId, out var categoryId))
        {
            try
            {
                category = await Context.Client.Rest.GetChannelAsync(categoryId) as CategoryGuildChannel
                    ?? throw new InvalidOperationException("The saved project category is not a category.");
                if (category.GuildId != guildId)
                    throw new InvalidOperationException("The saved project category belongs to another server.");
            }
            catch (RestException error) when ((int)error.StatusCode == 404)
            {
                category = await CreateCategoryAsync(guildId, projectId, ProjectName, connection);
            }
        }
        else
        {
            category = await CreateCategoryAsync(guildId, projectId, ProjectName, connection);
        }

        (string Name, string Type)[] channels =
        {
            ("initiatives", "initiatives"),
            ("issues", "issue"),
            ("features", "feature"),
            ("prs", "pr"),
            ("docs", "docs"),
            ("stats", "stats")
        };

        foreach (var (channelName, channelType) in channels)
        {
            ulong? savedChannelId = await FindChannelAsync(connection, projectId, channelName, channelType);
            if (savedChannelId is ulong existingChannelId)
            {
                try
                {
                    if (await Context.Client.Rest.GetChannelAsync(existingChannelId) is TextGuildChannel existing &&
                        existing.GuildId == guildId && existing.ParentId == category.Id)
                        continue;
                }
                catch (RestException error) when ((int)error.StatusCode == 404)
                {
                }
            }

            var properties = new GuildChannelProperties(channelName, ChannelType.TextGuildChannel)
            {
                ParentId = category.Id
            };
            var created = await Context.Client.Rest.CreateGuildChannelAsync(guildId, properties);
            try
            {
                await SaveChannelAsync(connection, projectId, channelName, channelType, created.Id);
            }
            catch (Exception saveError)
            {
                try
                {
                    await Context.Client.Rest.DeleteChannelAsync(created.Id);
                }
                catch (Exception cleanupError)
                {
                    logger.LogError(cleanupError,
                        "Could not remove Discord channel {ChannelId} after its project mapping failed to save.",
                        created.Id);
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
                throw;
            }
        }

>>>>>>> Stashed changes
        await ModifyResponseAsync(message =>
            message.Content = $"Project **{ProjectName}** is ready as `{key}` in {category.Name}.");
    }

<<<<<<< Updated upstream
    private async Task<CategoryGuildChannel> EnsureCategoryAsync(SqliteConnection connection, long projectId,
        ulong guildId, string? savedCategoryId, string name)
    {
        if (ulong.TryParse(savedCategoryId, out var categoryId))
        {
            try
            {
                if (await Context.Client.Rest.GetChannelAsync(categoryId) is CategoryGuildChannel category &&
                    category.GuildId == guildId)
                    return category;
            }
            catch (RestException error) when ((int)error.StatusCode == 404)
            {
            }
        }

        var created = await Context.Client.Rest.CreateGuildChannelAsync(guildId,
            new GuildChannelProperties(name, ChannelType.CategoryChannel));
        if (created is not CategoryGuildChannel createdCategory || createdCategory.GuildId != guildId)
            throw new InvalidOperationException("Discord did not create a category in the requested server.");

        try
        {
            using var save = connection.CreateCommand();
            save.CommandText = """
                UPDATE Project SET DiscordCategoryID=$category
                WHERE ID=$project AND ServerID=(SELECT ID FROM Server WHERE DiscordGuildID=$guild);
                """;
            save.Parameters.AddWithValue("$category", created.Id.ToString());
            save.Parameters.AddWithValue("$project", projectId);
            save.Parameters.AddWithValue("$guild", guildId.ToString());
            if (await save.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The project category could not be saved.");
        }
        catch (Exception saveError)
        {
            await DeleteOrphanAsync(created.Id, "category", saveError);
            throw;
        }

        return createdCategory;
    }

    private async Task EnsureChannelAsync(SqliteConnection connection, long projectId, ulong guildId,
        ulong categoryId, (string Name, string Type, ChannelType DiscordType) mapping)
    {
        var saved = await FindChannelAsync(connection, projectId, mapping.Name, mapping.Type);
        if (saved is { DiscordId: { } discordId })
        {
            try
            {
                var existing = await Context.Client.Rest.GetChannelAsync(discordId);
                if (existing is IGuildChannel guildChannel &&
                    IsExpectedChannel(guildChannel, mapping.DiscordType, guildId, categoryId))
                    return;
            }
            catch (RestException error) when ((int)error.StatusCode == 404)
            {
            }
        }

        var properties = new GuildChannelProperties(mapping.Name, mapping.DiscordType)
        {
            ParentId = categoryId
        };
        var created = await Context.Client.Rest.CreateGuildChannelAsync(guildId, properties);
        if (!IsExpectedChannel(created, mapping.DiscordType, guildId, categoryId))
            throw new InvalidOperationException($"Discord created an unexpected channel for #{mapping.Name}.");

        try
        {
            using var save = connection.CreateCommand();
            save.CommandText = saved is null
                ? """
                  INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type)
                  VALUES ($project, $channel, $name, $type);
                  """
                : """
                  UPDATE Channel SET DiscordChannelID=$channel
                  WHERE ID=$id AND ProjectID=$project;
                  """;
            save.Parameters.AddWithValue("$project", projectId);
            save.Parameters.AddWithValue("$channel", created.Id.ToString());
            if (saved is null)
            {
                save.Parameters.AddWithValue("$name", mapping.Name);
                save.Parameters.AddWithValue("$type", mapping.Type);
            }
            else
                save.Parameters.AddWithValue("$id", saved.Value.RowId);
            if (await save.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException($"The project channel #{mapping.Name} could not be saved.");
        }
        catch (Exception saveError)
        {
            await DeleteOrphanAsync(created.Id, $"channel #{mapping.Name}", saveError);
=======
    private async Task<CategoryGuildChannel> CreateCategoryAsync(ulong guildId, long projectId, string name,
        SqliteConnection connection)
    {
        var category = await Context.Client.Rest.CreateGuildChannelAsync(guildId,
            new GuildChannelProperties(name, ChannelType.CategoryChannel));
        try
        {
            if (category is not CategoryGuildChannel categoryChannel || categoryChannel.GuildId != guildId)
                throw new InvalidOperationException("Discord did not create a category in the requested server.");
            await SaveCategoryAsync(connection, projectId, category.Id);
            return categoryChannel;
        }
        catch (Exception saveError)
        {
            try
            {
                await Context.Client.Rest.DeleteChannelAsync(category.Id);
            }
            catch (Exception cleanupError)
            {
                logger.LogError(cleanupError,
                    "Could not remove Discord category {CategoryId} after its project mapping failed to save.",
                    category.Id);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
>>>>>>> Stashed changes
            throw;
        }
    }

<<<<<<< Updated upstream
    private static bool IsExpectedChannel(IGuildChannel channel, ChannelType expectedType, ulong guildId, ulong categoryId)
    {
        bool expected = expectedType switch
        {
            ChannelType.ForumGuildChannel => channel is ForumGuildChannel,
            ChannelType.TextGuildChannel => channel is TextGuildChannel,
            _ => false
        };
        ulong? parentId = channel switch
        {
            TextGuildChannel text => text.ParentId,
            ForumGuildChannel forum => forum.ParentId,
            _ => null
        };
        return expected && channel.GuildId == guildId && parentId == categoryId;
    }

    private async Task DeleteOrphanAsync(ulong channelId, string resourceName, Exception saveError)
    {
        try
        {
            await Context.Client.Rest.DeleteChannelAsync(channelId);
        }
        catch (Exception cleanupError)
        {
            logger.LogError(cleanupError,
                "Could not delete orphan Discord {ResourceName} {ChannelId} after its database save failed.",
                resourceName, channelId);
        }

        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(saveError).Throw();
    }

    private static async Task<(long RowId, ulong? DiscordId)?> FindChannelAsync(SqliteConnection connection,
        long projectId, string name, string type)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ID, DiscordChannelID FROM Channel
            WHERE ProjectID=$project AND Name=$name AND Type=$type
=======
    private async Task SaveCategoryAsync(SqliteConnection connection, long projectId, ulong categoryId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Project SET DiscordCategoryID=$category WHERE ID=$project;";
        command.Parameters.AddWithValue("$category", categoryId.ToString());
        command.Parameters.AddWithValue("$project", projectId);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The project category could not be saved.");
    }

    private static async Task<ulong?> FindChannelAsync(SqliteConnection connection, long projectId,
        string name, string type)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DiscordChannelID FROM Channel
            WHERE ProjectID=$project AND Name=$name AND Type=$type
              AND DiscordChannelID IS NOT NULL
>>>>>>> Stashed changes
            ORDER BY ID DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$type", type);
<<<<<<< Updated upstream
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;
        ulong? channelId = reader[1] is DBNull ? null :
            ulong.TryParse((string)reader[1], out var parsed) ? parsed : null;
        return (reader.GetInt64(0), channelId);
=======
        var value = await command.ExecuteScalarAsync();
        return value is string id && ulong.TryParse(id, out var channelId) ? channelId : null;
    }

    private static async Task SaveChannelAsync(SqliteConnection connection, long projectId, string name,
        string type, ulong channelId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type)
            VALUES ($project, $channel, $name, $type);
            """;
        command.Parameters.AddWithValue("$project", projectId);
        command.Parameters.AddWithValue("$channel", channelId.ToString());
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$type", type);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The project channel could not be saved.");
>>>>>>> Stashed changes
    }

    private static async Task ExecuteDatabase(SqliteConnection connection, SqliteTransaction transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarDatabase(SqliteConnection connection, SqliteTransaction transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
<<<<<<< Updated upstream
        return Convert.ToInt64(await NullableScalarDatabase(connection, transaction, sql, parameters));
    }

    private static async Task<long?> NullableScalarDatabase(SqliteConnection connection, SqliteTransaction transaction,
        string sql, params (string Name, object? Value)[] parameters)
    {
=======
>>>>>>> Stashed changes
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
<<<<<<< Updated upstream
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToInt64(value);
=======
        return Convert.ToInt64(await command.ExecuteScalarAsync());
>>>>>>> Stashed changes
    }
}
