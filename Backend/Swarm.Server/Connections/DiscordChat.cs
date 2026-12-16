using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Swarm.Server.Connections;

public sealed class ChatException(string code) : Exception(code);
public sealed record ChatRequest(Guid SessionId, string ChannelId, string? Content = null,
    string? ReplyToMessageId = null, int Limit = 20, string? BeforeMessageId = null, string? AfterMessageId = null,
    string? MessageId = null, string? Emoji = "👍", string? Query = null, string? AfterEmojiId = null);
public sealed record ChatChannel(string Id, string GuildId, string Name, string? ParentId, bool IsThread);
public sealed record ChatAttachment(string Name, string Url, string? ContentType = null, long? Size = null);
public sealed record ChatReaction(string Emoji, int Count, bool BotReacted);
public sealed record ChatMessage(string Id, string AuthorId, string AuthorName, bool IsBot,
    string Content, DateTimeOffset CreatedAt, string? ReplyToMessageId, ChatAttachment[] Attachments,
    string? Footer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatReaction[]? Reactions = null);
public sealed record ChatPage(ChatChannel Channel, ChatMessage[] Messages, string? NextBeforeMessageId,
    string? NextAfterMessageId);
public sealed record ChatSent(string ChannelId, string MessageId, string Url);
public sealed record ChatReacted(string ChannelId, string MessageId, string Emoji);
public sealed record ChatGuildEmoji(string Id, string Name, bool Animated, bool RoleRestricted,
    string ReactionEmoji, string MessageText);
public sealed record ChatEmojiPage(string GuildId, ChatGuildEmoji[] Emojis, string? NextAfterEmojiId);

public sealed record ChatReactionTarget(ulong MessageId, string Name, ulong? EmojiId)
{
    private static readonly Regex CustomEmoji = new(
        @"\A(?:<a?:([a-zA-Z0-9_]{2,32}):([0-9]{1,20})>|([a-zA-Z0-9_]{2,32}):([0-9]{1,20}))\z");

    public string Emoji => EmojiId is { } id ? $"{Name}:{id}" : Name;

    public static ChatReactionTarget Parse(ulong messageId, string? emoji)
    {
        if (emoji is not { Length: > 0 and <= 128 }) throw new ChatException("invalid_emoji");
        var custom = CustomEmoji.Match(emoji);
        if (custom.Success)
        {
            var name = custom.Groups[1].Success ? custom.Groups[1].Value : custom.Groups[3].Value;
            var id = custom.Groups[2].Success ? custom.Groups[2].Value : custom.Groups[4].Value;
            if (ulong.TryParse(id, out var emojiId) && emojiId != 0)
                return new(messageId, name, emojiId);
            throw new ChatException("invalid_emoji");
        }

        // Check the shape of one Unicode emoji without maintaining a versioned emoji list.
        // Discord makes the final determination of which sequences it supports.
        bool keycap = (emoji[0] is '#' or '*' or >= '0' and <= '9') && emoji[^1] == '\u20e3';
        if (!Rune.TryGetRuneAt(emoji, 0, out var first) ||
            (!keycap && (first.IsAscii || Rune.IsLetterOrDigit(first))) ||
            emoji.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
            StringInfo.GetNextTextElementLength(emoji) != emoji.Length)
            throw new ChatException("invalid_emoji");
        return new(messageId, emoji, null);
    }
}

/// <summary>Discord access is checked for the paired owner as well as the bot on every call.</summary>
public interface IDiscordChat
{
    Task<ChatChannel> GetChannelAsync(string ownerId, ulong channelId, bool write, CancellationToken ct,
        ChatReactionTarget? reaction = null);
    Task<ChatPage> ReadAsync(ChatChannel channel, int limit, ulong? before, ulong? after, CancellationToken ct);
    Task<ChatSent> SendAsync(ChatChannel channel, string content, ulong? replyTo,
        AgentAttribution attribution, CancellationToken ct);
    Task<ChatReacted> ReactAsync(ChatChannel channel, ChatReactionTarget reaction, CancellationToken ct);
    /// <summary>Posts the compact "requester → target" embed for an agent-to-agent request.</summary>
    Task<ChatSent> SendAgentRequestAsync(ChatChannel channel, AgentAttribution requester, string targetName,
        string prompt, CancellationToken ct);
    Task<ChatEmojiPage> ListEmojisAsync(ChatChannel channel, string? query, int limit, ulong? after, CancellationToken ct);
}

public sealed class DiscordChatService(SessionRegistry sessions, IDiscordChat discord)
{
    public async Task<object> ExecuteAsync(Guid connectionId, string kind, ChatRequest request, CancellationToken ct)
    {
        var session = sessions.FindConnected(connectionId, request.SessionId)
            ?? throw new ChatException("session_unavailable_or_not_allowed");
        var channelId = ParseId(request.ChannelId);
        bool write = kind == "discord.send";
        if (kind is not ("discord.channel" or "discord.read" or "discord.send" or "discord.react" or "discord.emojis"))
            throw new ChatException("unknown_message_type");
        if (request.Limit is < 1 or > 50 || (request.BeforeMessageId is not null && request.AfterMessageId is not null) || (write &&
            (string.IsNullOrWhiteSpace(request.Content) || request.Content.Length > 1800)))
            throw new ChatException("invalid_request");
        ulong? before = request.BeforeMessageId is null ? null : ParseId(request.BeforeMessageId);
        ulong? after = request.AfterMessageId is null ? null : ParseId(request.AfterMessageId);
        ulong? replyTo = request.ReplyToMessageId is null ? null : ParseId(request.ReplyToMessageId);
        var reaction = kind == "discord.react" ? ChatReactionTarget.Parse(ParseId(request.MessageId), request.Emoji) : null;
        if (kind == "discord.emojis" && request.Query is { Length: > 32 })
            throw new ChatException("invalid_request");
        ulong? afterEmoji = kind == "discord.emojis" && request.AfterEmojiId is not null ? ParseId(request.AfterEmojiId) : null;
        var channel = await discord.GetChannelAsync(session.Identity.OwnerId, channelId, write, ct, reaction);
        // Authorization may involve several REST calls. Recheck attachment ownership before acting.
        if (sessions.FindConnected(connectionId, request.SessionId) != session)
            throw new ChatException("session_unavailable_or_not_allowed");
        if (kind == "discord.channel") return channel;
        if (kind == "discord.read") return await discord.ReadAsync(channel, request.Limit, before, after, ct);
        if (kind == "discord.emojis") return await discord.ListEmojisAsync(channel, request.Query?.Trim(), request.Limit, afterEmoji, ct);
        if (reaction is not null) return await discord.ReactAsync(channel, reaction, ct);
        return await discord.SendAsync(channel, request.Content!, replyTo, AgentAttribution.FromSession(session), ct);
    }

    private static ulong ParseId(string? value) => value is { Length: > 0 and <= 20 } &&
        value.All(char.IsAsciiDigit) && ulong.TryParse(value, out var id) && id != 0
            ? id : throw new ChatException("invalid_discord_id");

    // Leave room for the response envelope within the shared 64 KiB socket frame.
    public static bool FitsPage(IReadOnlyList<ChatMessage> messages) =>
        JsonSerializer.SerializeToUtf8Bytes(messages, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length < 54 * 1024;
}
