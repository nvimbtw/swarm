using NetCord;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;
using NetCord.Rest;

namespace DiscordBot.Commands;

/// <summary>
/// Picks <c>@swarm</c> mentions off the gateway and handles them in the background, so slow delivery (Discord
/// REST, the connector's acknowledgment) never holds up other gateway events.
/// </summary>
public sealed class SwarmMentionGatewayHandler(GatewayClient client, SwarmMentionService mentions,
    Swarm.Server.Questions.QuestionService questions, ILogger<SwarmMentionGatewayHandler> logger)
    : IMessageCreateGatewayHandler
{
    // Enough for a busy channel; further mentions wait their turn instead of piling onto Discord and the connector.
    private static readonly SemaphoreSlim Concurrency = new(8, 8);

    public ValueTask HandleAsync(Message message)
    {
        ulong botId = client.Id;
        if (message.Type is not (MessageType.Default or MessageType.Reply)) return default;
        var mention = DiscordMentionClient.ToMention(message, message.GuildId);
        if (!SwarmMentionService.IsMention(mention, botId)) return default;
        _ = Task.Run(async () =>
        {
            await Concurrency.WaitAsync();
            try
            {
                // Replies to a question message belong to QuestionReplyGatewayHandler (they are answers).
                if (Swarm.Server.Questions.QuestionService.MayBeAnswer(mention, botId) &&
                    await questions.IsQuestionMessageAsync(mention.ReplyToMessageId!.Value)) return;
                await mentions.HandleAsync(mention, botId);
            }
            catch (Exception error)
            {
                logger.LogWarning("Could not handle @swarm mention {MessageId} ({ErrorType}).",
                    mention.Id, error.GetType().Name);
            }
            finally { Concurrency.Release(); }
        });
        return default;
    }
}

/// <summary>Discord REST for mentions: quiet replies (no notification, no mentions) and message lookups.</summary>
public sealed class DiscordMentionClient(RestClient rest) : IMentionDiscord
{
    public async Task<MentionMessage?> GetMessageAsync(ulong channelId, ulong messageId, CancellationToken ct)
    {
        try { return ToMention(await rest.GetMessageAsync(channelId, messageId, cancellationToken: ct), null); }
        catch (Exception error) when (error is RestException or HttpRequestException) { return null; }
    }

    public async Task<ulong> ReplyAsync(ulong channelId, ulong replyTo, string content, EmbedProperties? embed,
        CancellationToken ct) => (await rest.SendMessageAsync(channelId, new MessageProperties
    {
        Content = content,
        Embeds = embed is null ? null : [embed],
        Flags = MessageFlags.SuppressNotifications,
        // None also leaves out replied_user, so the person mentioning the bot is not pinged back.
        AllowedMentions = AllowedMentionsProperties.None,
        MessageReference = MessageReferenceProperties.Reply(replyTo, failIfNotExists: false)
    }, cancellationToken: ct)).Id;

    public Task EditAsync(ulong channelId, ulong messageId, string content, CancellationToken ct) =>
        rest.ModifyMessageAsync(channelId, messageId, message =>
        {
            message.Content = content;
            message.AllowedMentions = AllowedMentionsProperties.None;
        }, cancellationToken: ct);

    /// <summary>
    /// What Swarm reads from a Discord message. Without the privileged Message Content intent, Discord still sends
    /// the text of messages that mention the bot and of the bot's own messages; other replied-to text may be empty.
    /// </summary>
    public static MentionMessage ToMention(RestMessage message, ulong? guildId)
    {
        var replyTo = message.Type == MessageType.Reply ? message.MessageReference?.MessageId : null;
        return new(message.Id, message.ChannelId, guildId, message.Author.Id, DisplayName(message.Author),
            message.Author.IsBot, message.WebhookId is not null, message.Content ?? "",
            message.MentionedUsers.Select(user => user.Id).ToHashSet(),
            message.Attachments.Select(a => new MentionAttachment(a.FileName, a.Url)).ToArray(),
            message.Embeds.Select(e => new MentionEmbed(e.Title, e.Description, e.Footer?.Text)).ToArray(),
            replyTo is > 0 ? replyTo : null,
            message.ReferencedMessage is { } referenced ? ToMention(referenced, guildId) : null,
            message.MentionedUsers.GroupBy(user => user.Id)
                .ToDictionary(group => group.Key, group => DisplayName(group.First())));
    }

    private static string DisplayName(User user) =>
        (user as GuildUser)?.Nickname is { Length: > 0 } nickname ? nickname
        : user.GlobalName is { Length: > 0 } name ? name : user.Username;
}
