using DiscordBot.Commands;
using Swarm.Server.Jira;

namespace Swarm.Server.Issues;

/// <summary>
/// Prompts sent from a Jira issue's thread (its #jira forum post or a thread linked with /track) tell the agent
/// which issue they are about, are linked to that issue, and show the agent in the issue's embed while it works.
/// The issue is read from Jira with a short timeout; when Jira does not answer, the stored key and title are used.
/// This feature never writes to Jira.
/// </summary>
public sealed class IssuePromptContext(IssueThreadService threads, JiraClient jira, ILogger<IssuePromptContext> logger)
    : IPromptContextProvider
{
    public static readonly TimeSpan JiraTimeout = TimeSpan.FromSeconds(3);
    public const int MaxSummary = 200;

    public async Task<PromptContext?> GetAsync(ulong channelId, CancellationToken ct)
    {
        IssueThreadLink? link;
        try { link = await threads.FindByDiscordThreadAsync(channelId, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not look up the Jira issue of channel {Channel}.", channelId);
            return null;
        }
        if (link is null) return null;

        JiraItem? item = null;
        bool epic = false, known = false;
        if (jira.IsConfigured && !link.DeletedInJira)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(JiraTimeout);
            try
            {
                var issue = await jira.GetIssueAsync(link.Key, timeout.Token);
                if (JiraTracker.InProject(issue, link.JiraProject))
                {
                    item = JiraTracker.ToItem(jira, issue, full: false);
                    epic = JiraTracker.IsEpic(issue.GetProperty("fields"));
                    known = true;
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation(error, "Jira did not answer for {Key}; using the stored issue title.", link.Key);
            }
        }

        string? url = item?.Url ?? (jira.IsConfigured ? jira.BrowseUrl(link.Key) : null);
        return new(Blocks(link, item, epic, known, url), $"🔗 with Jira issue {link.Key} as context",
            // Every request is linked; only accepted ones change the embed.
            Submitted: reply => threads.LinkRequestAsync(link.ThreadRowId, reply.RequestId, item,
                refresh: reply.Status is "queued" or "injected", CancellationToken.None),
            Finished: _ => threads.RefreshAgentsAsync(link.ThreadRowId, null, CancellationToken.None));
    }

    /// <summary>The context, richest first: details and tool hint, details, a shorter summary, the key alone.</summary>
    public static IReadOnlyList<string> Blocks(IssueThreadLink link, JiraItem? item, bool epic, bool known, string? url)
    {
        string key = link.Key;
        string summary = OneLine(item?.Summary ?? StoredSummary(link));
        var facts = item is null
            ? link.DeletedInJira ? "deleted in Jira" : "Jira did not answer; details may be out of date"
            : string.Join(", ", new[] { item.Status, item.Type }.Where(x => !string.IsNullOrWhiteSpace(x)));
        string Line(int maxSummary) =>
            $"Jira issue {key}" + (summary.Length > 0 ? ": " + IssueEmbed.Clip(summary, maxSummary) : "") +
            (facts.Length > 0 ? $" ({facts})" : "") + (url is null ? "" : $" <{url}>");
        string tools = !known ? "work_item_get / work_item_update (initiative_get / initiative_update for an Epic)"
            : epic ? "initiative_get / initiative_update" : "work_item_get / work_item_update";
        string hint = $"This prompt was sent from the issue's Discord thread. Read or update the issue with the Swarm " +
            $"MCP tools {tools} (key {key}).";
        return
        [
            Line(MaxSummary) + "\n" + hint,
            Line(MaxSummary),
            $"Jira issue {key}" + (summary.Length > 0 ? ": " + IssueEmbed.Clip(summary, 60) : ""),
            $"Jira issue {key}"
        ];
    }

    /// <summary>Thread titles are "KEY: summary" (see <see cref="IssueThreadService.PostName"/>).</summary>
    private static string StoredSummary(IssueThreadLink link) =>
        link.Title.StartsWith(link.Key + ": ", StringComparison.Ordinal) ? link.Title[(link.Key.Length + 2)..] : "";

    private static string OneLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
}
