
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;

namespace DiscordBot.Commands;

public sealed class SetupProject(DatabaseService database) : ApplicationCommandModule<ApplicationCommandContext>
{
    public const string UpsertProjectSql = """
        INSERT INTO Project (ServerID, Key, Name, DiscordCategoryID, RepositoryURL, JiraProjectKey)
        SELECT ID, $key, $name, $category, $repository, $jira FROM Server WHERE DiscordGuildID=$guild
        ON CONFLICT(Key) DO UPDATE SET
            Name=excluded.Name,
            DiscordCategoryID=excluded.DiscordCategoryID,
            RepositoryURL=COALESCE(excluded.RepositoryURL, Project.RepositoryURL),
            JiraProjectKey=COALESCE(excluded.JiraProjectKey, Project.JiraProjectKey);
        """;

    // Seznam kanalov. Every Jira issue is one post in the #jira forum (see IssueThreadService).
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
                Content = "This command can only be used inside a Discord server!",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage());

        string? jiraProjectKey = ProjectProvisioning.NormalizeJiraProjectKey(JiraProject);
        if (JiraProject is not null && jiraProjectKey is null)
        {
            await ModifyResponseAsync(message =>
                message.Content = "`jira-project` must be a Jira project key, such as `SWARM`.");
            return;
        }

        ulong guildId = Context.Guild.Id;
        string key = string.IsNullOrWhiteSpace(ProjectKey)
            ? ProjectName.Trim().ToLowerInvariant().Replace(' ', '-')
            : ProjectKey.Trim();

        // Ustvari kategorijo
        var category = await Context.Client.Rest.CreateGuildChannelAsync(
            guildId,
            new GuildChannelProperties(ProjectName, ChannelType.CategoryChannel)
        );

        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var transaction = connection.BeginTransaction();
        async Task ExecuteDatabase(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var parameter in parameters)
                command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        await ExecuteDatabase("""
            INSERT INTO Server (DiscordGuildID, Name) VALUES ($guild, $name)
            ON CONFLICT(DiscordGuildID) DO UPDATE SET Name=excluded.Name;
            """, ("$guild", guildId.ToString()), ("$name", Context.Guild.Name));
        await ExecuteDatabase(UpsertProjectSql, ("$guild", guildId.ToString()), ("$key", key), ("$name", ProjectName),
            ("$category", category.Id.ToString()),
            ("$repository", (object?)RepositoryUrl), ("$jira", jiraProjectKey));

        // Ustvari kanale znotraj kategorije
        foreach(var (channelName, channelType, discordType) in Channels)
        {
            var channel = new GuildChannelProperties(
                channelName,
                discordType
            );

            channel.ParentId = category.Id;

            var created = await Context.Client.Rest.CreateGuildChannelAsync(guildId, channel);
            await ExecuteDatabase("""
                INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type)
                SELECT ID, $channel, $name, $type FROM Project WHERE Key=$key
                ON CONFLICT(DiscordChannelID) DO UPDATE SET
                    ProjectID=excluded.ProjectID, Name=excluded.Name, Type=excluded.Type;
                """, ("$key", key), ("$channel", created.Id.ToString()),
                ("$name", channelName), ("$type", channelType));
        }

        await transaction.CommitAsync();
        await ModifyResponseAsync(message =>
            message.Content = $"Project **{ProjectName}** has been created and linked as `{key}`.");
    }
}
