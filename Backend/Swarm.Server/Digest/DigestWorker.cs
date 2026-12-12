namespace Swarm.Server.Digest;

/// <summary>
/// Wakes at each project's digest time (and at least hourly, so clock or daylight-saving changes are noticed) and
/// posts the due digests. Failed posts are retried after <see cref="RetryDelay"/>.
/// </summary>
public sealed class DigestWorker(DigestService digests, DigestOptions options, TimeProvider time,
    ILogger<DigestWorker> logger) : BackgroundService
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(15), MaxSleep = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("The daily digest is disabled (SWARM_DIGEST_ENABLED).");
            return;
        }
        logger.LogInformation("Daily digest at {Time} {Zone}.", options.Time.ToString("HH:mm"), options.TimeZone.Id);
        while (!stoppingToken.IsCancellationRequested)
        {
            bool ok;
            try { ok = await digests.PostDueAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "The daily digest run failed.");
                ok = false;
            }
            var now = time.GetUtcNow();
            await Task.Delay(SleepFor(now, digests.Schedule.NextDue(now), ok), time, stoppingToken)
                .ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    /// <summary>Until the next digest time, but never longer than an hour, nor than the retry delay after a failure.</summary>
    public static TimeSpan SleepFor(DateTimeOffset now, DateTimeOffset nextDue, bool lastRunOk)
    {
        var sleep = nextDue - now;
        if (sleep > MaxSleep) sleep = MaxSleep;
        if (!lastRunOk && sleep > RetryDelay) sleep = RetryDelay;
        return sleep < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : sleep;
    }
}
