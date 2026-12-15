using System.Globalization;
using Swarm.Server.Db;
using Swarm.Server.Workspace;

namespace Swarm.Server.Jira;

/// <summary>`Jira:DoneRetentionDays` (appsettings) wins; otherwise JIRA_DONE_RETENTION_DAYS; default 30.</summary>
public sealed record JiraDoneCleanupOptions(int RetentionDays)
{
    public const int DefaultRetentionDays = 30;
    public const int MaxRetentionDays = 36500;

    public static JiraDoneCleanupOptions From(IConfiguration configuration)
    {
        string? raw = configuration["Jira:DoneRetentionDays"] ?? configuration["JIRA_DONE_RETENTION_DAYS"];
        return new(int.TryParse(raw, out int days) && days is > 0 and <= MaxRetentionDays
            ? days : DefaultRetentionDays);
    }
}

public sealed record JiraDoneCleanupResult(int Deleted, int Failed);

/// <summary>
/// Permanently deletes Jira issues in mapped projects that have been in the Done status category,
/// untouched, for the retention period. Subtasks are not force-deleted with their parent; they are
/// removed individually once they are Done and old enough.
/// </summary>
public sealed class JiraDoneCleanupService(DatabaseService database, JiraClient jira,
    JiraDoneCleanupOptions options, TimeProvider clock, ILogger<JiraDoneCleanupService> logger)
{
    public const int PageSize = 100;
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<JiraDoneCleanupResult> RunAsync(CancellationToken ct)
    {
        if (!jira.IsConfigured) return new(0, 0);
        await gate.WaitAsync(ct);
        try { return await RunCoreAsync(ct); }
        finally { gate.Release(); }
    }

    private async Task<JiraDoneCleanupResult> RunCoreAsync(CancellationToken ct)
    {
        var projects = await MappedProjectsAsync(ct);
        if (projects.Count == 0) return new(0, 0);

        string jql = $"project in ({string.Join(", ", projects.Select(JiraTracker.Quote))}) " +
            $"AND statusCategory = Done AND updated <= -{options.RetentionDays}d ORDER BY updated ASC";
        DateTimeOffset cutoff = clock.GetUtcNow().AddDays(-options.RetentionDays);
        int deleted = 0;
        var failed = new HashSet<string>(StringComparer.Ordinal);

        // Re-query the first page after each batch instead of following a page token: deleting
        // results moves the remaining issues into earlier offsets, so paging can skip them.
        while (!ct.IsCancellationRequested)
        {
            JiraSearchPage page;
            try { page = await jira.SearchAsync(jql, PageSize, null, ct); }
            catch (WorkspaceException error)
            {
                logger.LogWarning("Jira done-issue cleanup could not search: {Code}.", error.Code);
                break;
            }
            bool progress = false;
            foreach (var issue in page.Issues)
            {
                var item = JiraTracker.ToItem(jira, issue, full: false);
                // JQL filters these too; the local check is a guard against a misbehaving server.
                if (item.StatusCategory != "Done" || !OldEnough(item.Updated, cutoff) ||
                    failed.Contains(item.Key)) continue;
                try
                {
                    await jira.DeleteIssueAsync(item.Key, ct);
                    deleted++;
                    progress = true;
                    logger.LogInformation(
                        "Deleted Done Jira issue {Key} (last updated {Updated}, {Days}-day retention).",
                        item.Key, item.Updated, options.RetentionDays);
                }
                catch (WorkspaceException error)
                {
                    failed.Add(item.Key);
                    logger.LogWarning("Could not delete Done Jira issue {Key}: {Code}.", item.Key, error.Code);
                }
            }
            if (!progress || page.Issues.Count < PageSize) break;
        }

        return new(deleted, failed.Count);
    }

    private static bool OldEnough(string? updated, DateTimeOffset cutoff) =>
        DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) &&
        at <= cutoff;

    private async Task<List<string>> MappedProjectsAsync(CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT JiraProjectKey FROM Project
            WHERE JiraProjectKey IS NOT NULL AND TRIM(JiraProjectKey) <> ''
            ORDER BY JiraProjectKey;
            """;
        var projects = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) projects.Add(reader.GetString(0));
        return projects;
    }
}

public sealed class JiraDoneCleanupWorker(JiraDoneCleanupService cleanup,
    ILogger<JiraDoneCleanupWorker> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await cleanup.RunAsync(stoppingToken);
                if (result.Deleted > 0 || result.Failed > 0)
                    logger.LogInformation("Jira done-issue cleanup finished: {Deleted} deleted, {Failed} failed.",
                        result.Deleted, result.Failed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Jira done-issue cleanup failed; it will retry on the next run.");
            }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
