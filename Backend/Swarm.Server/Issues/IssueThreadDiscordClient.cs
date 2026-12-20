using NetCord;
using NetCord.Rest;

namespace Swarm.Server.Issues;

/// <summary>NetCord REST implementation of <see cref="IIssueThreadDiscord"/>.</summary>
public sealed class IssueThreadDiscordClient(RestClient rest) : IIssueThreadDiscord
{
    private const int UnknownChannel = 10003, UnknownMessage = 10008, ThreadArchived = 50083;

    public async Task<IssueChannel?> GetChannelAsync(ulong channelId, CancellationToken ct)
    {
        Channel channel;
        try { channel = await rest.GetChannelAsync(channelId, cancellationToken: ct); }
        catch (RestException error) when (error.Error?.Code == UnknownChannel || (int)error.StatusCode == 404)
        {
            return null;
        }
        return channel switch
        {
            GuildThread thread => new IssueChannel(thread.Id, thread.GuildId, IssueChannelKind.Thread, thread.Name,
                thread.ParentId, (thread as PublicGuildThread)?.AppliedTags?.ToList() ?? [],
                thread.Metadata.Archived, thread.Metadata.Locked),
            ForumGuildChannel forum => new IssueChannel(forum.Id, forum.GuildId, IssueChannelKind.Forum, forum.Name,
                forum.ParentId),
            CategoryGuildChannel category => new IssueChannel(category.Id, category.GuildId,
                IssueChannelKind.Category, category.Name),
            TextGuildChannel text => new IssueChannel(text.Id, text.GuildId, IssueChannelKind.Text, text.Name,
                text.ParentId),
            IGuildChannel other => new IssueChannel(other.Id, other.GuildId, IssueChannelKind.Other, other.Name),
            _ => new IssueChannel(channel.Id, 0, IssueChannelKind.Other, "")
        };
    }

    public async Task<ulong> CreateForumAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct)
    {
        var forum = await rest.CreateGuildChannelAsync(guildId,
            new GuildChannelProperties(name, ChannelType.ForumGuildChannel) { ParentId = categoryId },
            cancellationToken: ct);
        return forum.Id;
    }

    public async Task<ulong> CreateTextChannelAsync(ulong guildId, ulong categoryId, string name, CancellationToken ct)
    {
        var channel = await rest.CreateGuildChannelAsync(guildId,
            new GuildChannelProperties(name, ChannelType.TextGuildChannel)
            {
                ParentId = categoryId,
                Topic = "Agent activity from Swarm: agent-to-agent requests, overlap warnings and the daily digest."
            },
            cancellationToken: ct);
        return channel.Id;
    }

    public async Task<IReadOnlyList<ForumTag>> GetForumTagsAsync(ulong forumId, CancellationToken ct) =>
        await rest.GetChannelAsync(forumId, cancellationToken: ct) is ForumGuildChannel forum
            ? forum.AvailableTags.Select(tag => new ForumTag(tag.Id, tag.Name)).ToList()
            : throw new InvalidOperationException("The saved #jira channel is not a forum.");

    public async Task<IReadOnlyList<ForumTag>> AddForumTagsAsync(ulong forumId, IReadOnlyList<string> names,
        CancellationToken ct)
    {
        if (await rest.GetChannelAsync(forumId, cancellationToken: ct) is not ForumGuildChannel forum)
            throw new InvalidOperationException("The saved #jira channel is not a forum.");
        // Discord replaces the whole list, so existing tags are sent back with their ids and settings.
        var tags = forum.AvailableTags.Select(tag => new ForumTagProperties(tag.Name)
            {
                Id = tag.Id, Moderated = tag.Moderated, EmojiId = tag.EmojiId, EmojiName = tag.EmojiName
            })
            .Concat(names.Select(name => new ForumTagProperties(name)))
            .ToList();
        var modified = await rest.ModifyGuildChannelAsync(forumId, options => options.WithAvailableTags(tags),
            cancellationToken: ct);
        return modified is ForumGuildChannel updated
            ? updated.AvailableTags.Select(tag => new ForumTag(tag.Id, tag.Name)).ToList()
            : await GetForumTagsAsync(forumId, ct);
    }

    public async Task<(ulong ThreadId, ulong MessageId)> CreateForumPostAsync(ulong forumId, string name,
        IssueEmbed embed, IReadOnlyList<ulong> tags, CancellationToken ct)
    {
        var message = new ForumGuildThreadMessageProperties
        {
            Embeds = [Render(embed)],
            Attachments = Attachments(embed),
            Flags = MessageFlags.SuppressNotifications,
            AllowedMentions = AllowedMentionsProperties.None
        };
        var post = await rest.CreateForumGuildThreadAsync(forumId,
            new ForumGuildThreadProperties(name, message) { AppliedTags = tags.Count == 0 ? null : tags },
            cancellationToken: ct);
        // A forum post's starter message has the same id as the post itself.
        return (post.Id, post.Message?.Id ?? post.Id);
    }

    public async Task<ulong> SendEmbedAsync(ulong channelId, IssueEmbed embed, CancellationToken ct)
    {
        var properties = new MessageProperties
        {
            Embeds = [Render(embed)],
            Attachments = Attachments(embed),
            AllowedMentions = AllowedMentionsProperties.None
        };
        try { return (await rest.SendMessageAsync(channelId, properties, cancellationToken: ct)).Id; }
        catch (RestException error) when (error.Error?.Code == ThreadArchived)
        {
            await rest.ModifyGuildChannelAsync(channelId, options => options.WithArchived(false), cancellationToken: ct);
            return (await rest.SendMessageAsync(channelId, properties, cancellationToken: ct)).Id;
        }
    }

    public Task PinAsync(ulong channelId, ulong messageId, CancellationToken ct) =>
        rest.PinMessageAsync(channelId, messageId, cancellationToken: ct);

    public async Task<EmbedEditResult> EditEmbedAsync(ulong channelId, ulong messageId, IssueEmbed embed,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await rest.ModifyMessageAsync(channelId, messageId, options =>
                {
                    options.Embeds = [Render(embed)];
                    options.Attachments = Attachments(embed);
                    options.AllowedMentions = AllowedMentionsProperties.None;
                }, cancellationToken: ct);
                return EmbedEditResult.Edited;
            }
            catch (RestException error) when (error.Error?.Code == UnknownMessage) { return EmbedEditResult.MessageMissing; }
            catch (RestException error) when (error.Error?.Code == UnknownChannel) { return EmbedEditResult.ChannelMissing; }
            catch (RestException error) when (error.Error?.Code == ThreadArchived && attempt == 0)
            {
                // Done issues' posts auto-archive; a Jira change brings the post back so the board stays true.
                await rest.ModifyGuildChannelAsync(channelId, options => options.WithArchived(false),
                    cancellationToken: ct);
            }
        }
    }

    public async Task ModifyThreadAsync(ulong threadId, string? name, IReadOnlyList<ulong>? tags, CancellationToken ct)
    {
        if (name is null && tags is null) return;
        await rest.ModifyGuildChannelAsync(threadId, options =>
        {
            options.WithArchived(false);
            if (name is not null) options.WithName(name);
            if (tags is not null) options.WithAppliedTags(tags);
        }, cancellationToken: ct);
    }

    private static AttachmentProperties[] Attachments(IssueEmbed embed) =>
        embed.AttachedDescription is { } text
            ? [new AttachmentProperties("issue.md", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)))]
            : [];

    private static EmbedProperties Render(IssueEmbed embed) => new()
    {
        Title = embed.Title,
        Url = embed.Url,
        Description = embed.Description,
        Color = new Color(embed.Color),
        Fields = embed.Fields.Select(field => new EmbedFieldProperties
        {
            Name = field.Name, Value = field.Value, Inline = field.Inline
        }).ToList(),
        Footer = new EmbedFooterProperties { Text = embed.Footer },
        Timestamp = embed.Timestamp
    };
}
