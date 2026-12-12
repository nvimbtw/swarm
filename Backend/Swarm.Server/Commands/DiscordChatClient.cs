using NetCord;
using NetCord.Rest;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class DiscordChatClient(RestClient rest) : IDiscordChat
{
    public async Task<ChatChannel> GetChannelAsync(string ownerId, ulong channelId, bool write, CancellationToken ct,
        ChatReactionTarget? reaction = null)
    {
        if (!ulong.TryParse(ownerId, out var userId)) throw new ChatException("discord_access_denied");
        var channel = await rest.GetChannelAsync(channelId, cancellationToken: ct);
        if (channel is not TextGuildChannel text) throw new ChatException("unsupported_discord_channel");
        var guild = await rest.GetGuildAsync(text.GuildId, cancellationToken: ct);
        var member = await rest.GetGuildUserAsync(text.GuildId, userId, cancellationToken: ct);
        IGuildChannel permissionsChannel = text;
        var thread = text as GuildThread;
        if (thread is not null)
            permissionsChannel = await rest.GetChannelAsync(thread.ParentId, cancellationToken: ct) as IGuildChannel
                ?? throw new ChatException("discord_access_denied");
        var permissions = member.GetChannelPermissions(guild, permissionsChannel);
        bool administrator = guild.OwnerId == userId || permissions.HasFlag(Permissions.Administrator);
        var required = Permissions.ViewChannel | (write
            ? thread is null ? Permissions.SendMessages : Permissions.SendMessagesInThreads
            : reaction is null ? Permissions.ReadMessageHistory : 0);
        if ((!administrator && (permissions & required) != required) ||
            ((write || reaction is not null) && (member.TimeOutUntil > DateTimeOffset.UtcNow || member.IsPending == true)))
            throw new ChatException("discord_access_denied");
        if (thread is PrivateGuildThread && !administrator && !permissions.HasFlag(Permissions.ManageThreads))
            await thread.GetUserAsync(userId, cancellationToken: ct); // Membership is separate from parent visibility.
        if ((write || reaction is not null) && thread is not null && (thread.Metadata.Archived || thread.Metadata.Locked))
            throw new ChatException("discord_thread_archived_or_locked");
        if (reaction is not null && !administrator)
        {
            if (!permissions.HasFlag(Permissions.ReadMessageHistory))
                throw new ChatException("discord_owner_missing_read_message_history");
            if (!permissions.HasFlag(Permissions.AddReactions))
                await RequireExistingReactionAsync(channelId, reaction, ct);
        }
        return new(channelId.ToString(), text.GuildId.ToString(), text.Name,
            text.ParentId?.ToString(), thread is not null);
    }

    public async Task<ChatPage> ReadAsync(ChatChannel channel, int limit, ulong? before, ulong? after, CancellationToken ct)
    {
        var messages = new List<ChatMessage>();
        bool more = false;
        var pagination = new PaginationProperties<ulong>
        {
            From = after ?? before,
            Direction = after is null ? PaginationDirection.Before : PaginationDirection.After,
            BatchSize = limit + 1
        };
        await foreach (var message in rest.GetMessagesAsync(ulong.Parse(channel.Id), pagination).WithCancellation(ct))
        {
            if (messages.Count == limit) { more = true; break; }
            var replyId = message.MessageReference?.MessageId;
            var item = new ChatMessage(message.Id.ToString(), message.Author.Id.ToString(),
                message.Author.GlobalName ?? message.Author.Username, message.Author.IsBot,
                message.Content, message.CreatedAt, replyId is > 0 ? replyId.ToString() : null,
                message.Attachments.Take(5).Select(a => new ChatAttachment(a.FileName, a.Url, a.ContentType, a.Size)).ToArray(),
                message.Embeds.Select(e => e.Footer?.Text).FirstOrDefault(text => text is not null),
                message.Reactions.Count == 0 ? null : message.Reactions.Select(r => new ChatReaction(
                    r.Emoji.Id is { } id ? r.Emoji.Name is { } name ? $"{name}:{id}" : id.ToString() : r.Emoji.Name!,
                    r.Count, r.Me || r.MeBurst)).ToArray());
            messages.Add(item);
            if (!DiscordChatService.FitsPage(messages))
            {
                messages.RemoveAt(messages.Count - 1);
                if (messages.Count == 0) throw new ChatException("discord_message_too_large");
                more = true;
                break;
            }
        }
        // NetCord reverses Discord's descending batches for forward pagination.
        if (after is null) messages.Reverse();
        if (messages.Count == 0) return new(channel, [], null, after?.ToString());
        var older = more || after is not null ? messages[0].Id : null;
        return new(channel, messages.ToArray(), older, messages[^1].Id);
    }

    public async Task<ChatSent> SendAsync(ChatChannel channel, string content, ulong? replyTo,
        AgentAttribution attribution, CancellationToken ct)
    {
        var channelId = ulong.Parse(channel.Id);
        var context = await AgentMessagePresentation.ResolveAsync(rest, attribution, channelId, ct, channel);
        var properties = AgentMessagePresentation.Create(content, attribution, channelId, context);
        properties.MessageReference = replyTo is { } id ? MessageReferenceProperties.Reply(id, failIfNotExists: true) : null;
        var message = await rest.SendMessageAsync(channelId, properties, cancellationToken: ct);
        return new(channel.Id, message.Id.ToString(),
            $"https://discord.com/channels/{channel.GuildId}/{channel.Id}/{message.Id}");
    }

    public async Task<ChatSent> SendAgentRequestAsync(ChatChannel channel, AgentAttribution requester,
        string targetName, string prompt, CancellationToken ct)
    {
        var channelId = ulong.Parse(channel.Id);
        var context = await AgentMessagePresentation.ResolveAsync(rest, requester, channelId, ct, channel);
        var message = await rest.SendMessageAsync(channelId,
            AgentMessagePresentation.AgentRequest(requester, targetName, prompt, channelId, context), cancellationToken: ct);
        return new(channel.Id, message.Id.ToString(),
            $"https://discord.com/channels/{channel.GuildId}/{channel.Id}/{message.Id}");
    }

    private async Task RequireExistingReactionAsync(ulong channelId, ChatReactionTarget reaction, CancellationToken ct)
    {
        RestMessage message;
        try { message = await rest.GetMessageAsync(channelId, reaction.MessageId, cancellationToken: ct); }
        catch (RestException error) when (error.Error?.Code == 10008)
        {
            throw new ChatException("discord_message_not_found");
        }
        catch (RestException error) when (error.Error?.Code == 50013)
        {
            throw new ChatException("discord_bot_missing_read_message_history");
        }

        // Discord only requires Add Reactions when this emoji is new to the message.
        if (!message.Reactions.Any(r => reaction.EmojiId is { } id
            ? r.Emoji.Id == id && r.Emoji.Name == reaction.Name
            : r.Emoji.Id is null && r.Emoji.Name == reaction.Name))
            throw new ChatException("discord_owner_missing_add_reactions");
    }

    public async Task<ChatReacted> ReactAsync(ChatChannel channel, ChatReactionTarget reaction, CancellationToken ct)
    {
        try
        {
            // NetCord escapes the full route segment when supplied as a single string.
            await rest.AddMessageReactionAsync(ulong.Parse(channel.Id), reaction.MessageId,
                new ReactionEmojiProperties(reaction.Emoji), cancellationToken: ct);
        }
        catch (RestException error)
        {
            switch (error.Error?.Code)
            {
                case 10008: throw new ChatException("discord_message_not_found");
                case 10014: throw new ChatException(reaction.EmojiId is null
                    ? "invalid_emoji" : "discord_custom_emoji_unknown_or_inaccessible");
                case 30010: throw new ChatException("discord_reaction_limit_reached");
                case 50013: throw new ChatException("discord_bot_missing_reaction_permissions");
                case 50083: throw new ChatException("discord_thread_archived_or_locked");
                default: throw;
            }
        }
        return new(channel.Id, reaction.MessageId.ToString(), reaction.Emoji);
    }

    public async Task<ChatEmojiPage> ListEmojisAsync(ChatChannel channel, string? query, int limit, ulong? after,
        CancellationToken ct)
    {
        var catalog = await rest.GetGuildEmojisAsync(ulong.Parse(channel.GuildId), cancellationToken: ct);
        var matches = catalog
            .Where(e => e.Available != false && e.Id > (after ?? 0) && e.Name is { } name &&
                        (query is null || name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => e.Id)
            .Take(limit + 1)
            .Select(e =>
            {
                string reaction = $"{e.Name}:{e.Id}";
                return new ChatGuildEmoji(e.Id.ToString(), e.Name!, e.Animated, e.AllowedRoles is { Count: > 0 },
                    reaction, e.ToString());
            }).ToArray();
        return matches.Length > limit
            ? new(channel.GuildId, matches[..limit], matches[limit - 1].Id)
            : new(channel.GuildId, matches, null);
    }
}
