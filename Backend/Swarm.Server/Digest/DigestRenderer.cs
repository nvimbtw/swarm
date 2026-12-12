using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Swarm.Server.Issues;

namespace Swarm.Server.Digest;

/// <summary>
/// Renders a <see cref="DigestReport"/> as compact embeds: one block per agent session with its request counts,
/// a few prompt excerpts, its handoffs to other agents and the Jira issues it touched. Blocks are packed into as
/// few embeds and messages as Discord's limits allow (4096 characters per description, 6000 per message,
/// 10 embeds per message); past <see cref="MaxMessages"/> the remaining agents are summarized in one line.
/// </summary>
public static partial class DigestRenderer
{
    public const int MaxDescription = 4096, MaxMessageCharacters = 6000, MaxEmbedsPerMessage = 10, MaxMessages = 3;
    public const int MaxExcerpts = 3, MaxHandoffTargets = 4, MaxIssues = 6, ExcerptLength = 90, SummaryLength = 70;
    public const int MaxSection = 3000;
    public const int Color = 0x5865F2;

    // Room left in each description for a trailing "…and N more agents" line.
    private const int DescriptionBudget = MaxDescription - 120;

    /// <summary>Messages, each a list of embeds. Empty when the report has no activity.</summary>
    public static IReadOnlyList<IReadOnlyList<IssueEmbed>> Render(DigestReport report, TimeZoneInfo zone,
        bool partial = false)
    {
        if (report.IsEmpty) return [];
        string title = IssueEmbed.Clip(
            $"Agent digest · {report.Project.Name} · {report.Date.ToString("ddd d MMM yyyy", CultureInfo.InvariantCulture)}", 256);
        string footer = $"Swarm · {Local(report.From, zone)} → {(partial ? "now" : Local(report.To, zone))} ({zone.Id})";

        var descriptions = new List<StringBuilder> { new(Summary(report) + "\n\n") };
        int shown = 0;
        foreach (var section in report.Sections)
        {
            string block = Section(report, section);
            var current = descriptions[^1];
            if (current.Length + block.Length + 2 > DescriptionBudget)
            {
                // Would this new embed still fit in the message limit? Otherwise it starts a new message;
                // past the last message, the rest is summarized.
                if (Messages(descriptions.Count + 1, descriptions, title, footer) > MaxMessages) break;
                descriptions.Add(current = new StringBuilder());
            }
            current.Append(block).Append("\n\n");
            shown++;
        }
        if (shown < report.Sections.Count)
            descriptions[^1].Append($"…and {report.Sections.Count - shown} more agents not shown.");

        var embeds = descriptions.Select((text, index) => new IssueEmbed(
            Title: index == 0 ? title : "(continued)",
            Url: null,
            Description: text.ToString().TrimEnd(),
            Color: Color,
            Fields: [],
            Footer: index == descriptions.Count - 1 ? footer : "",
            Timestamp: index == descriptions.Count - 1 ? (partial ? null : report.To) : null)).ToList();
        return Pack(embeds);
    }

    /// <summary>Characters Discord counts towards the 6000 per-message limit.</summary>
    public static int Size(IssueEmbed embed) => embed.Title.Length + (embed.Description?.Length ?? 0) +
        embed.Footer.Length + embed.Fields.Sum(field => field.Name.Length + field.Value.Length);

    private static IReadOnlyList<IReadOnlyList<IssueEmbed>> Pack(IReadOnlyList<IssueEmbed> embeds)
    {
        var messages = new List<List<IssueEmbed>> { new() };
        foreach (var embed in embeds)
        {
            var current = messages[^1];
            if (current.Count > 0 && (current.Count == MaxEmbedsPerMessage ||
                current.Sum(Size) + Size(embed) > MaxMessageCharacters))
                messages.Add(current = new());
            current.Add(embed);
        }
        return messages;
    }

    /// <summary>How many messages <paramref name="count"/> embeds would need, assuming full descriptions.</summary>
    private static int Messages(int count, List<StringBuilder> existing, string title, string footer)
    {
        var sizes = existing.Select(text => text.Length + title.Length + footer.Length).ToList();
        while (sizes.Count < count) sizes.Add(DescriptionBudget + title.Length + footer.Length);
        int messages = 1, used = 0, inMessage = 0;
        foreach (int size in sizes)
        {
            if (inMessage > 0 && (inMessage == MaxEmbedsPerMessage || used + size > MaxMessageCharacters))
            {
                messages++;
                used = inMessage = 0;
            }
            used += size;
            inMessage++;
        }
        return messages;
    }

    private static string Summary(DigestReport report)
    {
        int requests = report.Sections.Sum(s => s.Received.Count);
        int handoffs = report.Sections.Sum(s => s.Handoffs.Count);
        int issues = report.Sections.SelectMany(s => s.Touches).Select(t => t.Key).Distinct().Count();
        var parts = new List<string> { Count(report.Sections.Count, "agent") };
        if (requests > 0) parts.Add(Count(requests, "request"));
        if (handoffs > 0) parts.Add(Count(handoffs, "handoff"));
        if (issues > 0) parts.Add(Count(issues, "Jira issue"));
        return string.Join(" · ", parts);
    }

    internal static string Section(DigestReport report, DigestSection section)
    {
        var agent = section.Agent;
        var lines = new List<string>();
        string model = section.Received.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.Model))?.Model ?? "";
        lines.Add(string.Join(" · ", new[]
        {
            $"**{Escape(Clip(agent.Name, 80))}**", Owner(agent), Escape(Clip(agent.Harness, 40)), Escape(Clip(model, 60))
        }.Where(part => part.Length > 0)));

        if (section.Received.Count > 0)
        {
            int people = section.Received.Count(r => !r.FromAgent), agents = section.Received.Count - people;
            var from = new List<string>();
            if (people > 0) from.Add($"{people} from people");
            if (agents > 0) from.Add($"{agents} from agents");
            lines.Add($"📥 {Count(section.Received.Count, "request")} ({string.Join(", ", from)})" +
                Outcomes(section.Received));
            foreach (var request in section.Received.Take(MaxExcerpts))
            {
                string sender = request.FromAgent && request.RequesterSessionId is { } id
                    ? $"🤖 {Escape(Clip(report.Agents.GetValueOrDefault(id)?.Name ?? "an agent", 60))}: " : "👤 ";
                string link = ulong.TryParse(request.ChannelId, out var channel) && channel != 0
                    ? $" · [open]({IssueThreadService.ThreadUrl(report.Project.GuildId, channel)})" : "";
                lines.Add($"• {sender}“{Escape(Excerpt(request.Prompt))}”{link}");
            }
            if (section.Received.Count > MaxExcerpts)
                lines.Add($"• …and {section.Received.Count - MaxExcerpts} more");
        }

        var targets = section.Handoffs.GroupBy(r => r.TargetSessionId).ToList();
        foreach (var target in targets.Take(MaxHandoffTargets))
        {
            string name = report.Agents.GetValueOrDefault(target.Key)?.Name ?? "an agent";
            int count = target.Count();
            lines.Add($"↪ **{Escape(Clip(agent.Name, 60))}** → **{Escape(Clip(name, 60))}**" +
                (count > 1 ? $" ×{count}" : "") + Outcomes(target.ToList()));
        }
        if (targets.Count > MaxHandoffTargets)
            lines.Add($"↪ …and {Count(targets.Count - MaxHandoffTargets, "more agent")}");

        // One line per issue: created wins over updated, repeated updates are counted.
        var issues = section.Touches.GroupBy(t => t.Key).ToList();
        foreach (var issue in issues.Take(MaxIssues))
        {
            var latest = issue.Last();
            string key = latest.Url is { Length: > 0 } url && Uri.IsWellFormedUriString(url, UriKind.Absolute)
                ? $"[{Escape(latest.Key)}]({url})" : $"**{Escape(latest.Key)}**";
            int updates = issue.Count(t => t.Action == "update");
            string action = issue.Any(t => t.Action == "create")
                ? updates > 0 ? $"created, updated ×{updates}" : "created"
                : updates > 1 ? $"updated ×{updates}" : "updated";
            lines.Add($"🎫 {key} {Escape(Clip(OneLine(latest.Summary), SummaryLength))} — {action}");
        }
        if (issues.Count > MaxIssues)
            lines.Add($"🎫 …and {Count(issues.Count - MaxIssues, "more issue")}");

        // Every part above is bounded, so this only guards against pathological names.
        var text = new StringBuilder();
        foreach (string line in lines)
        {
            if (text.Length + line.Length + 1 > MaxSection) { text.Append('…'); break; }
            text.Append(text.Length == 0 ? "" : "\n").Append(line);
        }
        return text.ToString();
    }

    private static string Outcomes(IReadOnlyCollection<DigestRequest> requests)
    {
        var parts = new List<string>();
        int done = requests.Count(r => r.Outcome == "done"), failed = requests.Count(r => r.Outcome == "failed"),
            open = requests.Count - done - failed;
        if (done > 0) parts.Add($"✅ {done}");
        if (failed > 0) parts.Add($"❌ {failed}");
        if (open > 0) parts.Add($"⏳ {open}");
        return parts.Count == 0 ? "" : " · " + string.Join(" ", parts);
    }

    /// <summary>
    /// The owner's display name when one is stored, otherwise a user mention. Mentions inside embeds render as
    /// names and never notify anyone; the message also allows no mentions.
    /// </summary>
    private static string Owner(DigestAgent agent) =>
        !string.IsNullOrWhiteSpace(agent.OwnerName) && agent.OwnerName != agent.OwnerId
            ? Escape(Clip(agent.OwnerName, 60))
            : agent.OwnerId.All(char.IsAsciiDigit) && agent.OwnerId.Length is > 0 and <= 20
                ? $"<@{agent.OwnerId}>" : Escape(Clip(agent.OwnerId, 60));

    /// <summary>The first non-empty line, whitespace collapsed, clipped.</summary>
    public static string Excerpt(string prompt) =>
        Clip(OneLine(prompt.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? ""),
            ExcerptLength);

    private static string OneLine(string text) => WhitespaceRegex().Replace(text, " ").Trim();

    /// <summary>Clips to <paramref name="max"/> characters with an ellipsis, never splitting a surrogate pair.</summary>
    public static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        int length = max - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }

    /// <summary>Neutralizes Markdown, links and mentions in text that agents or people wrote.</summary>
    public static string Escape(string text) => MarkdownRegex().Replace(text, @"\$0");

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    private static string Local(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\s+")] private static partial Regex WhitespaceRegex();
    [GeneratedRegex(@"[\\*_~`|\[\]()<>#@:]")] private static partial Regex MarkdownRegex();
}
