namespace Swarm.Server.Db.Repositories;

/// <summary>Trusted server configuration provisions projects and guild membership, never MCP arguments.</summary>
public sealed class ProjectProvisioning(DatabaseService database)
{
    /// <summary>Upper-cased Jira project key, or null when the value is missing or not a key.</summary>
    public static string? NormalizeJiraProjectKey(string? value)
    {
        string? key = value?.Trim().ToUpperInvariant();
        return key is not null && System.Text.RegularExpressions.Regex.IsMatch(key, "^[A-Z][A-Z0-9_]{0,99}$") ? key : null;
    }

    public async Task ApplyAsync(IConfiguration configuration)
    {
        foreach (var project in configuration.GetSection("Workspace:Projects").GetChildren())
        {
            string key = project["Key"] ?? throw new InvalidOperationException("Project Key is required.");
            string guild = project["GuildId"] ?? throw new InvalidOperationException("Project GuildId is required.");
            string name = project["Name"] ?? key;
            if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || string.IsNullOrWhiteSpace(guild))
                throw new InvalidOperationException("Invalid project configuration.");
            string? jiraProjectKey = NormalizeJiraProjectKey(project["JiraProjectKey"]);
            if (project["JiraProjectKey"] is not null && jiraProjectKey is null)
                throw new InvalidOperationException("Invalid JiraProjectKey: use the Jira project key, such as SWARM.");
            await using var connection = database.CreateConnection();
            await connection.OpenAsync();
            using var transaction = connection.BeginTransaction();
            async Task Execute(string sql, params (string Name, object? Value)[] args) =>
                await DatabaseQueries.ExecuteAsync(connection, transaction, sql, default, args);
            async Task<long> Scalar(string sql, params (string Name, object? Value)[] args) =>
                await DatabaseQueries.ScalarLongAsync(connection, transaction, sql, default, args);
            await Execute("INSERT INTO Server (DiscordGuildID, Name) VALUES ($id, $name) ON CONFLICT(DiscordGuildID) DO NOTHING;",
                ("$id", guild), ("$name", project["ServerName"] ?? guild));
            long serverId = await Scalar("SELECT ID FROM Server WHERE DiscordGuildID=$id;", ("$id", guild));
            await Execute("INSERT INTO Project (ServerID, Key, Name) VALUES ($server, $key, $name) ON CONFLICT(Key) DO NOTHING;",
                ("$server", serverId), ("$key", key), ("$name", name));
            long? storedServerId = await NullableScalar(
                "SELECT ServerID FROM Project WHERE Key=$key;", ("$key", key));
            if (storedServerId != serverId)
                throw new InvalidOperationException("Project key already belongs to a different server.");

            await Execute("""
                UPDATE Project SET Name=$name,
                    RepositoryURL=COALESCE($repository, RepositoryURL),
                    JiraProjectKey=COALESCE($jira, JiraProjectKey)
                WHERE Key=$key AND ServerID=$server;
                """, ("$name", name), ("$repository", project["RepositoryUrl"]),
                ("$jira", jiraProjectKey), ("$key", key), ("$server", serverId));
            if (project["DiscordCategoryId"] is { } categoryId)
            {
                await Execute("UPDATE Project SET DiscordCategoryID=$category WHERE Key=$key AND ServerID=$server;",
                    ("$category", categoryId), ("$key", key), ("$server", serverId));
            }
            foreach (var channel in project.GetSection("Channels").GetChildren())
            {
                string channelName = channel["Name"] ?? channel.Key;
                string type = channel["Type"] ?? "text";
                if (channel["DiscordChannelId"] is { } channelId)
                {
                    await Execute("""
                        INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type)
                        SELECT ID, $channel, $name, $type FROM Project WHERE Key=$key AND ServerID=$server
                        ON CONFLICT(DiscordChannelID) DO UPDATE SET
                            ProjectID=(SELECT ID FROM Project WHERE Key=$key AND ServerID=$server),
                            Name=excluded.Name, Type=excluded.Type;
                        """, ("$channel", channelId), ("$name", channelName), ("$type", type),
                        ("$key", key), ("$server", serverId));
                }
            }
            foreach (var member in project.GetSection("MemberDiscordIds").GetChildren())
            {
                string owner = member.Value ?? throw new InvalidOperationException("Member ID is required.");
                long userId = await DatabaseQueries.EnsureUserAsync(connection, transaction, owner, default);
                await Execute("""
                    INSERT INTO Member (UserID, ServerID, DisplayName) VALUES ($user, $server, $name)
                    ON CONFLICT(UserID, ServerID) DO UPDATE SET LeftAt=NULL;
                    """, ("$user", userId), ("$server", serverId), ("$name", owner));
            }
            transaction.Commit();

            async Task<long?> NullableScalar(string sql, params (string Name, object? Value)[] args)
            {
                var result = await DatabaseQueries.ScalarLongAsync(connection, transaction, sql, default, args);
                return result == 0 ? null : result;
            }
        }
    }
}
