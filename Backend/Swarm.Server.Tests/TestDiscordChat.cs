using System.Collections.Concurrent;
using Swarm.Server.Connections;

sealed class TestDiscordChat : IDiscordChat
{
    public ConcurrentQueue<SentChat> Sent { get; } = new();
    private readonly ConcurrentDictionary<ChatReacted, byte> reactions = new();

    public Task<ChatChannel> GetChannelAsync(string ownerId, ulong channelId, bool write, CancellationToken ct,
        ChatReactionTarget? reaction = null)
    {
        if (ownerId is not ("owner" or "discord-test-owner") || channelId is not (123 or 456))
            throw new ChatException("discord_access_denied");
        return Task.FromResult(new ChatChannel(channelId.ToString(), "1", channelId == 456 ? "thread" : "general",
            channelId == 456 ? "123" : null, channelId == 456));
    }

    public async Task<ChatPage> ReadAsync(ChatChannel channel, int limit, ulong? before, ulong? after, CancellationToken ct)
    {
        await Task.Delay(150, ct); // Exercise multiplexing while Discord is slower than the socket.
        var messages = Enumerable.Range(1, 5).Select(i => new ChatMessage(i.ToString(), "99", "Person", false,
            $"Message {i} 🌍", DateTimeOffset.UnixEpoch.AddSeconds(i), i > 1 ? (i - 1).ToString() : null,
            channel.Id == "456" ? Attachments(i) : [], "Agent: test sender",
            reactions.Keys.Where(r => r.ChannelId == channel.Id && r.MessageId == i.ToString())
                .OrderBy(r => r.Emoji, StringComparer.Ordinal).Select(r => new ChatReaction(r.Emoji, 1, true))
                .ToArray() is { Length: > 0 } items ? items : null))
            .Where(m => before is null || ulong.Parse(m.Id) < before)
            .Where(m => after is null || ulong.Parse(m.Id) > after);
        var page = (after is null ? messages.TakeLast(limit) : messages.Take(limit)).ToArray();
        return new(channel, page, page.Length != 0 && page[0].Id != "1" ? page[0].Id : null,
            page.LastOrDefault()?.Id ?? after?.ToString());
    }

    private static ChatAttachment[] Attachments(int message) => message switch
    {
        5 => [Cdn("large.png", 4 * 1024 * 1024 + 1), Cdn("stream-large.png"),
            Cdn("old-link.png"), Cdn("redirect.png"), Cdn("first.jpg", type: "image/jpeg")],
        4 => [new("second.webp", "https://media.discordapp.net/attachments/456/11/second.webp?ex=123&hm=test%2Fsignature"),
            Cdn("third.png"), Cdn("over-count.png"), Cdn("notes.txt", type: "text/plain"),
            new("outside.png", "https://cdn.discordapp.com.example/attachments/outside.png", "image/png")],
        3 => [Cdn("full.png"), Cdn("almost-full.png"), Cdn("over-total.png"), Cdn("fits-remaining.gif", type: "image/gif")],
        _ => []
    };

    private static ChatAttachment Cdn(string name, int? size = null, string type = "image/png") =>
        new(name, $"https://cdn.discordapp.com/attachments/456/11/{name}?ex=123&hm=test%2Fsignature", type, size);

    public Task<ChatSent> SendAsync(ChatChannel channel, string content, ulong? replyTo,
        AgentAttribution attribution, CancellationToken ct)
    {
        Sent.Enqueue(new(channel.Id, content, replyTo?.ToString(), attribution));
        return Task.FromResult(new ChatSent(channel.Id, "900", $"https://discord.com/channels/1/{channel.Id}/900"));
    }

    public Task<ChatSent> SendAgentRequestAsync(ChatChannel channel, AgentAttribution requester, string targetName,
        string prompt, CancellationToken ct)
    {
        Sent.Enqueue(new(channel.Id, $"{requester.AgentName} → {targetName}: {prompt}", null, requester));
        return Task.FromResult(new ChatSent(channel.Id, "900", $"https://discord.com/channels/1/{channel.Id}/900"));
    }

    public Task<ChatReacted> ReactAsync(ChatChannel channel, ChatReactionTarget reaction, CancellationToken ct)
    {
        if (reaction.MessageId is < 1 or > 5) throw new ChatException("discord_message_not_found");
        var result = new ChatReacted(channel.Id, reaction.MessageId.ToString(), reaction.Emoji);
        reactions.TryAdd(result, 0);
        return Task.FromResult(result);
    }

    public Task<ChatEmojiPage> ListEmojisAsync(ChatChannel channel, string? query, int limit, ulong? after,
        CancellationToken ct)
    {
        ChatGuildEmoji wave = new("123456789", "wave", true, false, "wave:123456789", "<a:wave:123456789>");
        ChatGuildEmoji[] emojis = (after ?? 0) < 123456789 &&
            (query is null || wave.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ? [wave] : [];
        return Task.FromResult(new ChatEmojiPage(channel.GuildId, emojis, null));
    }
}

sealed record SentChat(string ChannelId, string Content, string? ReplyTo, AgentAttribution Attribution);
