using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Swarm.Server.Db;

namespace Swarm.Server.Issues;

/// <summary>
/// Each provisioned project's <c>#agents</c> text channel, where Swarm posts agent activity that has no Discord
/// thread of its own (agent-to-agent requests started locally, overlap warnings, the daily digest). Like the
/// <c>#jira</c> forum, it is created the first time it is needed under the project's saved category, and
/// recreated if someone deletes it.
/// </summary>
public sealed class ProjectAgentChannel(DatabaseService database, IIssueThreadDiscord discord,
    ILogger<ProjectAgentChannel> logger)
{
    public const string ChannelName = "agents", ChannelType = "agents";

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>
    /// The project's #agents channel, creating it when missing. 0 when the project is not provisioned, has no
    /// saved Discord category, or Discord refuses; callers then skip the post.
    /// </summary>
    public async Task<ulong> ResolveAsync(string? projectKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectKey)) return 0;
        var gate = _locks.GetOrAdd(projectKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            return await EnsureAsync(connection, projectKey, ct);
        }
        catch (Exception error) when (error is HttpRequestException or NetCord.Rest.RestException
            or InvalidOperationException)
        {
            logger.LogWarning("Could not resolve the #agents channel for project {Project} ({ErrorType}).",
                projectKey, error.GetType().Name);
            return 0;
        }
        finally { gate.Release(); }
    }

    private async Task<ulong> EnsureAsync(SqliteConnection connection, string projectKey, CancellationToken ct)
    {
        long projectId;
        string guild;
        string? category;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT p.ID, s.DiscordGuildID, p.DiscordCategoryID
                FROM Project p JOIN Server s ON s.ID=p.ServerID WHERE p.Key=$key;
                """;
            command.Parameters.AddWithValue("$key", projectKey);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return 0;
            (projectId, guild, category) = (reader.GetInt64(0), reader.GetString(1), reader[2] as string);
        }

        long? row = null;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ID, DiscordChannelID FROM Channel WHERE ProjectID=$project AND Type=$type ORDER BY ID LIMIT 1;";
            command.Parameters.AddWithValue("$project", projectId);
            command.Parameters.AddWithValue("$type", ChannelType);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                row = reader.GetInt64(0);
                if (reader[1] is string saved && ulong.TryParse(saved, out var channelId) &&
                    await discord.GetChannelAsync(channelId, ct) is { Kind: IssueChannelKind.Text })
                    return channelId;
            }
        }

        if (!ulong.TryParse(category, out var categoryId) || !ulong.TryParse(guild, out var guildId)) return 0;
        ulong created = await discord.CreateTextChannelAsync(guildId, categoryId, ChannelName, ct);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = row is null
                ? "INSERT INTO Channel (ProjectID, DiscordChannelID, Name, Type) VALUES ($project, $channel, $name, $type);"
                : "UPDATE Channel SET DiscordChannelID=$channel WHERE ID=$row;";
            command.Parameters.AddWithValue("$project", projectId);
            command.Parameters.AddWithValue("$channel", created.ToString());
            command.Parameters.AddWithValue("$name", ChannelName);
            command.Parameters.AddWithValue("$type", ChannelType);
            command.Parameters.AddWithValue("$row", (object?)row ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(ct);
        }
        return created;
    }
}
