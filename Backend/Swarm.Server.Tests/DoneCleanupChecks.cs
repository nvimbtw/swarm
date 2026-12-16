using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Jira;

/// <summary>Jira Done-issue retention cleanup checks against FakeJira only.</summary>
static class DoneCleanupChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        var defaultOptions = JiraDoneCleanupOptions.From(new ConfigurationBuilder().Build());
        Check(!defaultOptions.Enabled, "Done cleanup is off unless a retention period is configured");
        var envOptions = JiraDoneCleanupOptions.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["JIRA_DONE_RETENTION_DAYS"] = "7" }).Build());
        Check(envOptions.Enabled && envOptions.RetentionDays == 7,
            "JIRA_DONE_RETENTION_DAYS turns cleanup on with that retention period");
        var appOptions = JiraDoneCleanupOptions.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["JIRA_DONE_RETENTION_DAYS"] = "7", ["Jira:DoneRetentionDays"] = "14"
            }).Build());
        Check(appOptions.RetentionDays == 14, "Jira:DoneRetentionDays wins over the environment variable");
        var invalidOptions = JiraDoneCleanupOptions.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["JIRA_DONE_RETENTION_DAYS"] = "0" }).Build());
        Check(!invalidOptions.Enabled && invalidOptions.Configured == "0", "Non-positive retention leaves cleanup off");
        var hugeOptions = JiraDoneCleanupOptions.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["JIRA_DONE_RETENTION_DAYS"] = "999999999" }).Build());
        Check(!hugeOptions.Enabled, "Out-of-range retention leaves cleanup off");

        await CleanupAsync();
        Console.WriteLine("Jira Done issue cleanup checks passed.");
    }

    private static async Task CleanupAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "swarm", ["Workspace:Projects:0:GuildId"] = "1",
            ["Workspace:Projects:0:JiraProjectKey"] = FakeJira.Project
        }).Build();
        await new ProjectProvisioning(database).ApplyAsync(configuration);

        var clock = new TestClock { Now = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero) };
        var fake = new FakeJira { Now = clock.Now };
        string failingKey = fake.SeedIssue("Old done but forbidden", "Done", clock.Now.AddDays(-40));
        string oldDone = fake.SeedIssue("Old done", "Done", clock.Now.AddDays(-31));
        string recentDone = fake.SeedIssue("Recent done", "Done", clock.Now.AddDays(-29));
        string oldOpen = fake.SeedIssue("Old open", "To Do", clock.Now.AddDays(-60));
        string oldProgress = fake.SeedIssue("Old in progress", "In Progress", clock.Now.AddDays(-60));
        string oldDoneEpic = fake.SeedIssue("Old done epic", "Done", clock.Now.AddDays(-45), type: "Epic");
        int initialCount = fake.IssueCount;

        var client = fake.Client();
        var disabled = new JiraDoneCleanupService(database, client, JiraDoneCleanupOptions.Disabled, clock,
            NullLogger<JiraDoneCleanupService>.Instance);
        Check(await disabled.RunAsync(default) == new JiraDoneCleanupResult(0, 0) && fake.Requests.IsEmpty,
            "Without a retention period the cleanup makes no Jira requests");
        var service = new JiraDoneCleanupService(database, client, new JiraDoneCleanupOptions(30), clock,
            NullLogger<JiraDoneCleanupService>.Instance);

        fake.Override = request => request.Method == HttpMethod.Delete &&
            request.RequestUri!.AbsolutePath.EndsWith("/" + failingKey)
                ? FakeJira.Error(HttpStatusCode.Forbidden, ["Delete issues permission is required."])
                : null;
        var first = await service.RunAsync(default);
        Check(first.Deleted == 2 && first.Failed == 1, $"Only old Done issues are deleted: {first}");
        Check(fake.IssueCount == initialCount - 2, "Deleted issues are gone from Jira");
        Check(fake.Requests.Any(r => r.Method == "DELETE" && r.Path == "/rest/api/3/issue/" + oldDone) &&
              fake.Requests.Any(r => r.Method == "DELETE" && r.Path == "/rest/api/3/issue/" + oldDoneEpic),
            "Old Done issues are deleted through the Jira issue endpoint");
        Check(fake.Requests.Where(r => r.Method == "DELETE")
                .All(r => !r.Path.Contains("deleteSubtasks", StringComparison.OrdinalIgnoreCase)),
            "Cleanup does not force-delete subtasks with their parent");
        Check(fake.Requests.Any(r => r.Method == "POST" && r.Path == "/rest/api/3/search/jql"),
            "Cleanup searches Jira with a scoped JQL query");
        foreach (string kept in new[] { recentDone, oldOpen, oldProgress })
            Check(!fake.Requests.Any(r => r.Method == "DELETE" && r.Path.EndsWith("/" + kept)),
                $"{kept} must not be deleted");

        fake.Override = null;
        var retry = await service.RunAsync(default);
        Check(retry.Deleted == 1 && retry.Failed == 0, $"A failed deletion is retried on the next run: {retry}");
        Check(fake.IssueCount == 3, "Only recent Done and unfinished old issues remain");
        var noop = await service.RunAsync(default);
        Check(noop == new JiraDoneCleanupResult(0, 0), "A second run with nothing left deletes nothing");

        for (int i = 0; i < 105; i++)
            fake.SeedIssue($"Old done batch {i}", "Done", clock.Now.AddDays(-60 - i));
        var batch = await service.RunAsync(default);
        Check(batch == new JiraDoneCleanupResult(105, 0), $"Cleanup deletes more than one page: {batch}");
        Check(fake.IssueCount == 3, "Only the recent Done and unfinished old issues remain after batching");

        using var unmappedFixture = new TestDatabase();
        await new CreateDatabase(unmappedFixture.Database).InitializeAsync();
        var unmappedFake = new FakeJira();
        var unmappedClient = unmappedFake.Client();
        var unmappedService = new JiraDoneCleanupService(unmappedFixture.Database, unmappedClient,
            new JiraDoneCleanupOptions(30), clock, NullLogger<JiraDoneCleanupService>.Instance);
        Check(await unmappedService.RunAsync(default) == new JiraDoneCleanupResult(0, 0),
            "Projects without a Jira mapping are not cleaned");
        Check(unmappedFake.Requests.IsEmpty, "Unmapped setups make no Jira requests");
    }
}
