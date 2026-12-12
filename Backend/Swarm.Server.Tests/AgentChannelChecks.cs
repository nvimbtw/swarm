using Microsoft.Extensions.Logging.Abstractions;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;

/// <summary>The per-project #agents channel against FakeIssueDiscord only.</summary>
static class AgentChannelChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1",
            ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
            ["Workspace:Projects:0:MemberDiscordIds:0"] = "1001",
            // Provisioned, but without a Discord category: nothing can be created.
            ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "2",
            ["Workspace:Projects:1:MemberDiscordIds:0"] = "1001"
        }).Build());
        var discord = new FakeIssueDiscord();
        var channels = new ProjectAgentChannel(database, discord, NullLogger<ProjectAgentChannel>.Instance);

        ulong first = await channels.ResolveAsync("alpha", default);
        Check(first != 0 && discord.Channels[first] is { Kind: IssueChannelKind.Text, Name: "agents" } created &&
            created.ParentId == FakeIssueDiscord.Category, "#agents is created under the project category");
        Check(await channels.ResolveAsync("alpha", default) == first && discord.Count("create-text") == 1,
            "An existing #agents channel is reused");

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => channels.ResolveAsync("alpha", default)));
        Check(concurrent.All(id => id == first) && discord.Count("create-text") == 1, "Concurrent lookups create nothing new");

        discord.Channels.Remove(first);
        ulong recreated = await channels.ResolveAsync("alpha", default);
        Check(recreated != 0 && recreated != first && discord.Count("create-text") == 2, "A deleted #agents is recreated");
        Check(await Scalar(database, "SELECT COUNT(*) FROM Channel WHERE Type='agents';") == 1,
            "The recreated channel reuses its Channel row");

        Check(await channels.ResolveAsync("beta", default) == 0, "No category: no #agents");
        Check(await channels.ResolveAsync("missing", default) == 0, "Unknown project: no #agents");
        Check(await channels.ResolveAsync(null, default) == 0, "No project: no #agents");

        discord.Channels.Remove(recreated);
        discord.Down = true;
        Check(await channels.ResolveAsync("alpha", default) == 0, "A Discord outage skips the post instead of failing");

        Console.WriteLine("Per-project #agents channel checks passed.");
    }

    private static async Task<long> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
