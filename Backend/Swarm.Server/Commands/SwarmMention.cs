using System.Text;
using NetCord.Rest;
using Swarm.Server.Classi;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed record MentionAttachment(string FileName, string Url);

public sealed record MentionEmbed(string? Title, string? Description, string? Footer);

/// <summary>A message the mention needs, reduced to what Swarm reads. <see cref="UserNames"/> resolves <c>&lt;@id&gt;</c>.</summary>
public sealed record MentionMessage(
    ulong Id,
    ulong ChannelId,
    ulong? GuildId,
    ulong AuthorId,
    string AuthorName,
    bool AuthorIsBot,
    bool IsWebhook,
    string Content,
    IReadOnlyCollection<ulong> MentionedUserIds,
    IReadOnlyList<MentionAttachment> Attachments,
    IReadOnlyList<MentionEmbed> Embeds,
    ulong? ReplyToMessageId = null,
    MentionMessage? ReplyTo = null,
    IReadOnlyDictionary<ulong, string>? UserNames = null);

/// <summary>The Discord calls a mention makes. Every post is a quiet reply without mentions.</summary>
public interface IMentionDiscord
{
    /// <summary>The replied-to message when the gateway did not include it; null if it is gone or unreadable.</summary>
    Task<MentionMessage?> GetMessageAsync(ulong channelId, ulong messageId, CancellationToken ct);

    /// <summary>Posts a quiet reply to <paramref name="replyTo"/> and returns its ID.</summary>
    Task<ulong> ReplyAsync(ulong channelId, ulong replyTo, string content, EmbedProperties? embed, CancellationToken ct);

    Task EditAsync(ulong channelId, ulong messageId, string content, CancellationToken ct);
}

public enum MentionOutcome { Ignored, Help, Refused, Sent }

/// <summary>
/// <c>@swarm &lt;prompt&gt;</c>: the casual way to prompt an agent from a channel or thread. A reply to an agent's
/// message goes to that agent; anything else goes to the caller's default worker here, then their personal default.
/// Whatever is chosen is the only candidate: an offline or forbidden target is reported, never substituted.
/// </summary>
public sealed class SwarmMentionService(SessionRegistry sessions, WorkerDefaults defaults,
    AgentPromptDelivery delivery, IMentionDiscord discord)
{
    public const int MaxPrompt = 4000;

    public const string HelpText =
        "Mention me with a prompt, e.g. `@swarm what are you working on?` It goes to your default worker here " +
        "(`/setup-worker set`), or to your personal default. Reply to an agent's message to prompt that agent " +
        "instead. `/workers` shows the defaults set here.";

    /// <summary>Whether this message is a deliberate <c>@swarm</c> mention from a person in a server.</summary>
    public static bool IsMention(MentionMessage message, ulong botId) =>
        message.GuildId is not null && !message.AuthorIsBot && !message.IsWebhook && message.AuthorId != botId &&
        // An explicit mention in the text, which Discord also resolved: a reply's implicit ping of the
        // bot's message, @everyone/@here and role mentions don't count.
        message.MentionedUserIds.Contains(botId) &&
        (message.Content.Contains($"<@{botId}>") || message.Content.Contains($"<@!{botId}>"));

    public async Task<MentionOutcome> HandleAsync(MentionMessage message, ulong botId, CancellationToken ct = default)
    {
        if (!IsMention(message, botId)) return MentionOutcome.Ignored;
        var user = message.AuthorId.ToString();
        var text = Readable(StripMention(message.Content, botId), message.UserNames, botId);
        if (text.Length == 0 && message.Attachments.Count == 0)
        {
            await ReplyAsync(message, HelpText, ct);
            return MentionOutcome.Help;
        }

        var replied = message.ReplyTo;
        if (replied is null && message.ReplyToMessageId is { } replyId)
            replied = await discord.GetMessageAsync(message.ChannelId, replyId, ct);

        // A reply to the bot's own agent post or receipt goes to that agent. Only messages the bot authored are
        // trusted: their footers are server-written, while anyone can type "Session: …" into their own message.
        RegisteredSession? target;
        string? agentName = null;
        if (replied is not null && replied.AuthorId == botId && !replied.IsWebhook &&
            replied.Embeds.Select(e => AgentMessagePresentation.SessionFromFooter(e.Footer))
                .FirstOrDefault(id => id is not null) is { } repliedSession)
        {
            var access = await sessions.CheckAccessAsync(user, repliedSession, ct);
            if (!access.Allowed)
            {
                await ReplyAsync(message, sessions.IsRegistered(repliedSession)
                    ? "Not sent: you can't prompt the agent you replied to. " + access.Explanation
                    : "Not sent: the agent you replied to is offline. It wasn't sent anywhere else; " +
                      "reconnect it, or mention me outside a reply to use your default worker.", ct);
                return MentionOutcome.Refused;
            }
            target = access.Session!;
            agentName = target.Name;
        }
        else
        {
            var resolved = await defaults.ResolveAsync(user, message.ChannelId, ct);
            if (resolved.Session is null)
            {
                await ReplyAsync(message, resolved.Explanation, ct);
                return MentionOutcome.Refused;
            }
            target = resolved.Session;
        }

        var own = OwnPart(text, message.Attachments);
        if (own.Length > MaxPrompt)
        {
            await ReplyAsync(message, $"Not sent: your message and attachment links are over {MaxPrompt} characters.", ct);
            return MentionOutcome.Refused;
        }
        var quoted = replied is null ? null : Quote(replied, agentName, botId);

        // The receipt shows what the person typed; the agent also gets the quoted context.
        var note = replied is null ? "" : $"\n-# ↩ with the message from {Inline(DisplayName(replied, agentName))} as context";
        var receiptText = own.Length + note.Length <= 4096 ? own + note : own; // Embed description limit.
        ulong receiptId = 0;
        await delivery.DeliverAsync(new(
                async (content, receipt) =>
                    receiptId = await discord.ReplyAsync(message.ChannelId, message.Id, content, receipt, ct),
                content => receiptId == 0 ? Task.CompletedTask
                    : discord.EditAsync(message.ChannelId, receiptId, content, ct)),
            user, message.ChannelId, target, BuildPrompt(own, quoted), receiptText: receiptText,
            // Added context (the thread's Jira issue) takes room from the quoted message, never from the person's text.
            promptWithin: budget => BuildPrompt(own, quoted, budget));
        return MentionOutcome.Sent;
    }

    private Task ReplyAsync(MentionMessage message, string content, CancellationToken ct) =>
        discord.ReplyAsync(message.ChannelId, message.Id, content, null, ct);

    public static string StripMention(string content, ulong botId) =>
        content.Replace($"<@!{botId}>", " ").Replace($"<@{botId}>", " ").Trim();

    /// <summary>Turns other user mentions into readable names so the agent sees who was meant.</summary>
    private static string Readable(string content, IReadOnlyDictionary<ulong, string>? names, ulong botId)
    {
        if (names is null) return content;
        foreach (var (id, name) in names)
        {
            var label = id == botId ? "@swarm" : "@" + name;
            content = content.Replace($"<@{id}>", label).Replace($"<@!{id}>", label);
        }
        return content;
    }

    private static string OwnPart(string text, IReadOnlyList<MentionAttachment> attachments)
    {
        if (attachments.Count == 0) return text;
        var builder = new StringBuilder(text);
        if (text.Length > 0) builder.Append("\n\n");
        builder.Append("Attachments:");
        foreach (var attachment in attachments) builder.Append($"\n- {attachment.FileName}: {attachment.Url}");
        return builder.ToString();
    }

    /// <summary>The replied-to message as context: who wrote it, its text, and its attachment links.</summary>
    public sealed record QuotedMessage(string Author, string Text, IReadOnlyList<MentionAttachment> Attachments);

    private static QuotedMessage Quote(MentionMessage replied, string? agentName, ulong botId)
    {
        var parts = new List<string>();
        if (replied.Content.Trim() is { Length: > 0 } content) parts.Add(Readable(content, replied.UserNames, botId));
        // Bot embeds carry the text of receipts, agent-to-agent requests and #jira posts.
        if (replied.AuthorIsBot)
            foreach (var embed in replied.Embeds)
                parts.AddRange(new[] { embed.Title, embed.Description }.Where(x => !string.IsNullOrWhiteSpace(x))!);
        return new(DisplayName(replied, agentName), string.Join("\n", parts), replied.Attachments);
    }

    private static string DisplayName(MentionMessage replied, string? agentName) =>
        agentName is null ? replied.AuthorName : $"agent {agentName}";

    /// <summary>
    /// The person's own text (with attachment links) always survives whole; the quoted context is cut to fit
    /// <paramref name="max"/> (<see cref="MaxPrompt"/>): first its text, then its attachment links, and finally all of it.
    /// </summary>
    public static string BuildPrompt(string own, QuotedMessage? quoted, int max = MaxPrompt)
    {
        if (quoted is null) return own;
        var header = $"\n\n---\nContext: this is a reply to a Discord message from {Inline(quoted.Author)}:\n";
        var links = quoted.Attachments.Select(a => $"\n[attachment] {a.FileName}: {a.Url}").ToList();
        string text = quoted.Text.Length == 0 && links.Count == 0 ? "(no readable text)" : quoted.Text;
        for (int keep = links.Count; keep >= 0; keep--)
        {
            var tail = string.Concat(links.Take(keep));
            int budget = max - own.Length - header.Length - tail.Length;
            // Shorten the quoted text before dropping links, but keep a useful excerpt while links remain.
            if (QuoteToFit(text, budget, keep == 0 ? 1 : Math.Min(text.Length, 40)) is { } fitted)
                return own + header + fitted + tail;
        }
        return own;
    }

    /// <summary>
    /// <paramref name="text"/> as Markdown quote lines within <paramref name="budget"/> characters, cut with "…"
    /// when needed; null when fewer than <paramref name="minimum"/> characters of it would fit.
    /// </summary>
    private static string? QuoteToFit(string text, int budget, int minimum)
    {
        if (text.Length == 0) return budget >= 0 ? "" : null;
        static int Cost(char c) => c == '\n' ? 3 : 1; // "\n" becomes "\n> ".
        int used = 2, length = 0; // The first line's "> ".
        while (length < text.Length && used + Cost(text[length]) <= budget) used += Cost(text[length++]);
        if (length < text.Length)
        {
            // Make room for the ellipsis without splitting a surrogate pair.
            while (length > 0 && (used + 1 > budget || char.IsHighSurrogate(text[length - 1])))
                used -= Cost(text[--length]);
            if (length < minimum || used + 1 > budget) return null;
            return "> " + (text[..length] + "…").Replace("\n", "\n> ");
        }
        return used <= budget ? "> " + text.Replace("\n", "\n> ") : null;
    }

    private static string Inline(string value) =>
        string.Concat(value.Where(c => !char.IsControl(c))).Replace("`", "'").Replace("*", "");
}
