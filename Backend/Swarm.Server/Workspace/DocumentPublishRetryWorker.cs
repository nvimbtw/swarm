using Swarm.Server.Db;

namespace Swarm.Server.Workspace;

/// <summary>
/// Retries document revisions that failed to post to Discord, so they do not wait for the next document write
/// in the same project. Runs shortly after startup and then every <see cref="Interval"/>.
/// </summary>
public sealed class DocumentPublishRetryWorker(DatabaseService database, IWorkspaceDiscordPublisher publisher,
    ILogger<DocumentPublishRetryWorker> logger) : BackgroundService
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RetryAllAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Retrying pending document publishes failed; trying again later.");
            }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Publishes pending revisions of every project that has some. One project's failure does not stop the rest.</summary>
    public async Task RetryAllAsync(CancellationToken ct)
    {
        foreach (long projectId in await ProjectsWithPendingRevisionsAsync(ct))
        {
            try
            {
                await publisher.PublishPendingDocumentsAsync(projectId, ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not retry pending documents of project {ProjectId}.", projectId);
            }
        }
    }

    private async Task<List<long>> ProjectsWithPendingRevisionsAsync(CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        // 'publishing' rows are included so claims abandoned by a crash are picked up once they go stale.
        command.CommandText = """
            SELECT DISTINCT d.ProjectID
            FROM DocumentRevision r
            JOIN Document d ON d.ID=r.DocumentID
            WHERE d.DeletedAt IS NULL AND r.PublishState IN ('pending', 'publishing')
            ORDER BY d.ProjectID;
            """;
        var projects = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) projects.Add(reader.GetInt64(0));
        return projects;
    }
}
