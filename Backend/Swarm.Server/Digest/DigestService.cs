using System.Globalization;
using Swarm.Server.Issues;

namespace Swarm.Server.Digest;

/// <summary>A /digest reply: either a message for the caller or the digest's messages.</summary>
public sealed record DigestReply(string? Message, IReadOnlyList<IReadOnlyList<IssueEmbed>> Parts);

/// <summary>
/// The daily team digest: once per project per day, one quiet message in the project's #agents channel listing
/// what each agent did (see <see cref="DigestRenderer"/>). Days without activity post nothing. The posted day
/// is recorded per project, so restarts and catch-up runs never post the same day twice.
/// </summary>
public sealed class DigestService(DigestRepository data, DigestOptions options, ProjectAgentChannel agentsChannel,
    IDigestDiscord poster, IIssueThreadDiscord channels, TimeProvider time, ILogger<DigestService> logger)
{
    public DigestSchedule Schedule { get; } = options.Schedule;

    public async Task<DigestReport> BuildAsync(DigestProject project, DateOnly date, CancellationToken ct)
    {
        var (from, to) = Schedule.Window(date);
        return await data.ReadAsync(project, date, from, to, ct);
    }

    public IReadOnlyList<IReadOnlyList<IssueEmbed>> Render(DigestReport report) =>
        DigestRenderer.Render(report, options.TimeZone, partial: time.GetUtcNow() < report.To);

    /// <summary>
    /// Posts the most recent due day's digest for every project that has not had it yet. A backend that was
    /// down at digest time catches up when it starts. False when a post failed and should be retried soon.
    /// </summary>
    public async Task<bool> PostDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var date = Schedule.LatestDue(now);
        bool ok = true;
        foreach (var project in await data.ProjectsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try { ok &= await PostAsync(project, date, now, ct); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Daily digest for project {Project} failed.", project.Key);
                ok = false;
            }
        }
        return ok;
    }

    private async Task<bool> PostAsync(DigestProject project, DateOnly date, DateTimeOffset now, CancellationToken ct)
    {
        if (await data.LastPostedAsync(project.Id, ct) is { } last && last >= date) return true;
        var report = await BuildAsync(project, date, ct);
        if (report.IsEmpty) return true;
        // Projects without a Discord category have no #agents channel and simply get no digest.
        ulong channel = await agentsChannel.ResolveAsync(project.Key, ct);
        if (channel == 0) return true;

        var (claimed, previous) = await data.ClaimAsync(project.Id, date, now, ct);
        if (!claimed) return true;
        var parts = DigestRenderer.Render(report, options.TimeZone);
        int posted = 0;
        try
        {
            foreach (var part in parts)
            {
                ulong message = await poster.PostAsync(channel, part, ct);
                if (posted++ == 0) await data.CompleteAsync(project.Id, message, ct);
            }
            logger.LogInformation("Posted the {Date} digest for project {Project} ({Agents} agents).",
                DigestRepository.DateText(date), project.Key, report.Sections.Count);
            return true;
        }
        catch (Exception error) when (error is not OperationCanceledException && posted == 0)
        {
            // Nothing reached Discord, so the day can be retried. Once a part is posted it never is again.
            await data.ReleaseAsync(project.Id, date, previous, CancellationToken.None);
            logger.LogWarning("Could not post the {Date} digest for project {Project} ({ErrorType}); will retry.",
                DigestRepository.DateText(date), project.Key, error.GetType().Name);
            return false;
        }
    }

    /// <summary>/digest [date] in <paramref name="channelId"/>: the digest of the channel's project.</summary>
    public async Task<DigestReply> ForChannelAsync(ulong guildId, ulong channelId, ulong userId, string? rawDate,
        CancellationToken ct)
    {
        var today = Schedule.LocalDate(time.GetUtcNow());
        if (ParseDate(rawDate, today) is not { } date)
            return new("Use a date such as `2026-12-12`, `today` or `yesterday`.", []);
        if (date > today) return new("That day hasn't happened yet.", []);

        var here = await channels.GetChannelAsync(channelId, ct);
        if (here is null || here.GuildId != guildId) return new("I can't see this channel.", []);
        var ids = new HashSet<ulong> { here.Id };
        if (here.ParentId is ulong parentId)
        {
            ids.Add(parentId);
            // A thread's parent is a channel; that channel's parent is the project category.
            if (here.Kind == IssueChannelKind.Thread && await channels.GetChannelAsync(parentId, ct) is { ParentId: ulong category })
                ids.Add(category);
        }
        var projects = await data.ProjectsForChannelsAsync(guildId, ids, ct);
        if (projects.Count == 0)
            return new("This channel isn't part of a Swarm project. Run `/digest` in a channel of the project's category.", []);
        if (projects.Count > 1)
            return new("This channel belongs to several Swarm projects (" +
                string.Join(", ", projects.Select(p => $"`{p.Key}`")) + "). Run `/digest` in a project channel.", []);
        var project = projects[0];
        if (!await data.IsActiveMemberAsync(project.ServerId, userId, ct))
            return new($"You're not an active member of project `{project.Key}`.", []);

        var report = await BuildAsync(project, date, ct);
        string day = date.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture);
        return report.IsEmpty
            ? new($"No agent activity in `{project.Key}` for {day}.", [])
            : new(null, Render(report));
    }

    private static DateOnly? ParseDate(string? raw, DateOnly today)
    {
        string value = raw?.Trim().ToLowerInvariant() ?? "";
        if (value is "" or "today") return today;
        if (value == "yesterday") return today.AddDays(-1);
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var date) ? date : null;
    }
}
