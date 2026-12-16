using Swarm.Server.Jira;

namespace Swarm.Server.Issues;

public enum IssueChannelKind { Text, Forum, Thread, Category, Other }

/// <summary>What the issue-thread service needs to know about a Discord channel.</summary>
public sealed record IssueChannel(ulong Id, ulong GuildId, IssueChannelKind Kind, string Name,
    ulong? ParentId = null, IReadOnlyList<ulong>? AppliedTags = null, bool Archived = false, bool Locked = false);

public sealed record ForumTag(ulong Id, string Name);

public sealed record IssueEmbedField(string Name, string Value, bool Inline = true);

/// <summary>Neutral embed model: the Discord client renders it, tests inspect it.</summary>
public sealed record IssueEmbed(string Title, string? Url, string? Description, int Color,
    IReadOnlyList<IssueEmbedField> Fields, string Footer, DateTimeOffset? Timestamp = null)
{
    public const int ToDoColor = 0x8590A2, InProgressColor = 0x1D7AFC, DoneColor = 0x22A06B, DeletedColor = 0xC9372C;

    /// <param name="agents">The agent field (who is working on the issue), merged into every render.</param>
    public static IssueEmbed From(JiraItem item, bool deleted = false, IssueEmbedField? agents = null)
    {
        string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
        var fields = new List<IssueEmbedField>
        {
            new("Status", Or(item.Status, "—")),
            new("Type", Or(item.Type, "—")),
            new("Assignee", Or(item.Assignee, "Unassigned")),
            new("Labels", item.Labels.Count == 0 ? "—" : Clip(string.Join(", ", item.Labels.Select(l => $"`{l}`")), 1024)),
            new("Epic", item.Parent is { } parent
                ? Clip(parent.Summary is { Length: > 0 } s ? $"{parent.Key}: {s}" : parent.Key, 1024) : "—", Inline: false)
        };
        if (agents is not null) fields.Add(agents);
        int color = deleted ? DeletedColor : item.StatusCategory switch
        {
            "Done" => DoneColor,
            "In Progress" => InProgressColor,
            _ => ToDoColor
        };
        DateTimeOffset? timestamp = DateTimeOffset.TryParse(item.Updated, out var updated) ? updated : null;
        return new IssueEmbed(
            Title: Clip($"{item.Key}: {item.Summary}", 256),
            Url: deleted ? null : item.Url,
            Description: deleted ? "🗑️ This issue was deleted in Jira. The thread is kept for its history." : null,
            Color: color,
            Fields: fields,
            Footer: deleted ? "Jira · deleted" : "Jira · updates automatically",
            Timestamp: timestamp);
    }

    public static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}

public enum EmbedEditResult { Edited, MessageMissing, ChannelMissing }

/// <summary>
/// The Discord REST calls issue threads need. Production uses <see cref="IssueThreadDiscordClient"/>;
/// tests use an in-memory fake, so nothing is ever posted to a real Discord.
/// </summary>
public interface IIssueThreadDiscord
{
    /// <summary>Null when the channel no longer exists.</summary>
    Task<IssueChannel?> GetChannelAsync(ulong channelId, CancellationToken ct);
    Task<ulong> CreateForumAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct);
    /// <summary>Creates a text channel under the category, such as a project's #agents channel.</summary>
    Task<ulong> CreateTextChannelAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct);
    Task<IReadOnlyList<ForumTag>> GetForumTagsAsync(ulong forumId, CancellationToken ct);
    /// <summary>Adds tags by name, keeping the existing ones; returns the forum's full tag list.</summary>
    Task<IReadOnlyList<ForumTag>> AddForumTagsAsync(ulong forumId, IReadOnlyList<string> names, CancellationToken ct);
    /// <summary>Creates a forum post whose starter message is the embed. Returns the post (thread) and message ids.</summary>
    Task<(ulong ThreadId, ulong MessageId)> CreateForumPostAsync(ulong forumId, string name, IssueEmbed embed,
        IReadOnlyList<ulong> tags, CancellationToken ct);
    Task<ulong> SendEmbedAsync(ulong channelId, IssueEmbed embed, CancellationToken ct);
    Task PinAsync(ulong channelId, ulong messageId, CancellationToken ct);
    Task<EmbedEditResult> EditEmbedAsync(ulong channelId, ulong messageId, IssueEmbed embed, CancellationToken ct);
    /// <summary>Renames a thread and/or replaces its applied forum tags; unarchives it when needed.</summary>
    Task ModifyThreadAsync(ulong threadId, string? name, IReadOnlyList<ulong>? tags, CancellationToken ct);
}
