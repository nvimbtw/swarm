using NetCord;
using NetCord.Gateway;
using NetCord.Hosting.Gateway;
using NetCord.Rest;
using NetCord.Services.ComponentInteractions;
using Swarm.Server.Connections;
using Swarm.Server.Questions;

namespace DiscordBot.Commands;

/// <summary>The question message: embed, quick-answer buttons, the "Answer…" button and its modal.</summary>
public static class QuestionPresentation
{
    // Custom IDs are "<prefix>:<question id>[:<option index>]"; NetCord splits parameters on ':'.
    public const string OptionPrefix = "swarm-q", AnswerPrefix = "swarm-q-answer", ModalPrefix = "swarm-q-modal",
        AnswerInput = "answer";
    public const int OpenColor = 0x5865F2, AnsweredColor = 0x22A06B, UnknownColor = 0xF0B232, ExpiredColor = 0x8590A2;

    public static EmbedProperties Embed(QuestionView view, string? footer) => new()
    {
        Title = Clip($"❓ {view.AgentName} asks", 256),
        Description = view.Text,
        Color = new(view.State switch
        {
            "open" => OpenColor,
            "answered" or "delivered" => AnsweredColor,
            "delivery_unknown" => UnknownColor,
            _ => ExpiredColor
        }),
        Fields = Fields(view),
        Footer = footer is null ? null : new EmbedFooterProperties { Text = footer }
    };

    private static List<EmbedFieldProperties> Fields(QuestionView view)
    {
        var fields = new List<EmbedFieldProperties>();
        if (view.Answer is { } answer)
        {
            fields.Add(new() { Name = "Answer", Value = Clip(answer, 1024) });
            fields.Add(new() { Name = "Answered by", Value = Clip(view.AnsweredBy ?? "someone", 256), Inline = true });
        }
        if (view.Open)
            fields.Add(new() { Name = "Answer", Value = (view.Options.Count > 0 ? "Pick an option, or use" : "Use") +
                $" **Answer…** or reply to this message. The first answer is sent to the agent. " +
                $"Expires <t:{view.ExpiresAt.ToUnixTimeSeconds()}:R>." });
        if (view.Status is { } status) fields.Add(new() { Name = "Status", Value = Clip(status, 1024), Inline = true });
        return fields;
    }

    /// <summary>Options in the first row (at most five), "Answer…" in the second. Closed questions keep them, disabled.</summary>
    public static List<IMessageComponentProperties> Components(QuestionView view)
    {
        var rows = new List<IMessageComponentProperties>();
        if (view.Options.Count > 0)
            rows.Add(new ActionRowProperties(view.Options.Select((option, index) =>
                (IActionRowComponentProperties)new ButtonProperties($"{OptionPrefix}:{view.Id}:{index}",
                    Clip(option, 80), ButtonStyle.Secondary) { Disabled = !view.Open })));
        rows.Add(new ActionRowProperties([
            new ButtonProperties($"{AnswerPrefix}:{view.Id}", "Answer…", ButtonStyle.Primary) { Disabled = !view.Open }
        ]));
        return rows;
    }

    public static ModalProperties Modal(long questionId) => new($"{ModalPrefix}:{questionId}", "Answer the agent",
    [
        new LabelProperties("Your answer",
            new TextInputProperties(AnswerInput, TextInputStyle.Paragraph)
            {
                MinLength = 1,
                MaxLength = QuestionService.MaxAnswer,
                Required = true
            })
    ]);

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}

/// <summary>Discord REST for question messages: quiet posts (no notification, no mentions) and in-place edits.</summary>
public sealed class QuestionDiscordClient(RestClient rest) : IQuestionDiscord
{
    public async Task<ulong> PostAsync(ChatChannel channel, AgentAttribution agent, QuestionView view, ulong? replyTo,
        CancellationToken ct)
    {
        var channelId = ulong.Parse(channel.Id);
        var context = await AgentMessagePresentation.ResolveAsync(rest, agent, channelId, ct, channel);
        // The attribution footer names the session, so an @swarm reply to a closed question reaches the same agent.
        string footer = AgentMessagePresentation.Footer(agent, channelId, context) + $"\nQuestion: {view.Id}";
        var message = await rest.SendMessageAsync(channelId, new MessageProperties
        {
            Flags = MessageFlags.SuppressNotifications,
            AllowedMentions = AllowedMentionsProperties.None,
            Embeds = [QuestionPresentation.Embed(view, footer)],
            Components = QuestionPresentation.Components(view),
            MessageReference = replyTo is { } id ? MessageReferenceProperties.Reply(id, failIfNotExists: false) : null
        }, cancellationToken: ct);
        return message.Id;
    }

    public async Task UpdateAsync(ulong channelId, ulong messageId, QuestionView view, CancellationToken ct)
    {
        var current = await rest.GetMessageAsync(channelId, messageId, cancellationToken: ct);
        string? footer = current.Embeds.FirstOrDefault()?.Footer?.Text;
        await rest.ModifyMessageAsync(channelId, messageId, message =>
        {
            message.Embeds = [QuestionPresentation.Embed(view, footer)];
            message.Components = QuestionPresentation.Components(view);
            message.AllowedMentions = AllowedMentionsProperties.None;
        }, cancellationToken: ct);
    }
}

/// <summary>Quick-answer buttons and the "Answer…" button. Every reply to the person clicking is ephemeral.</summary>
public sealed class QuestionButtons(QuestionService questions) : ComponentInteractionModule<ButtonInteractionContext>
{
    [ComponentInteraction(QuestionPresentation.OptionPrefix)]
    public async Task OptionAsync(long questionId, int index)
    {
        // Acknowledge within Discord's three seconds; delivery waits up to 12 s for the connector.
        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        var result = await questions.AnswerOptionAsync(questionId, index, Context.User.Id.ToString(),
            QuestionNames.Of(Context.User), Context.Interaction.Id.ToString());
        await ModifyResponseAsync(message => message.Content = result.Message);
    }

    [ComponentInteraction(QuestionPresentation.AnswerPrefix)]
    public async Task OpenAsync(long questionId)
    {
        var check = await questions.CanAnswerAsync(questionId, Context.User.Id.ToString());
        await RespondAsync(check.Accepted
            ? InteractionCallback.Modal(QuestionPresentation.Modal(questionId))
            : InteractionCallback.Message(new() { Content = check.Message, Flags = MessageFlags.Ephemeral }));
    }
}

/// <summary>The "Answer…" modal. Modals work without the privileged Message Content intent.</summary>
public sealed class QuestionModal(QuestionService questions) : ComponentInteractionModule<ModalInteractionContext>
{
    [ComponentInteraction(QuestionPresentation.ModalPrefix)]
    public async Task SubmitAsync(long questionId)
    {
        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        string answer = Context.Components.OfType<Label>().Select(label => label.Component).OfType<TextInput>()
            .FirstOrDefault(input => input.CustomId == QuestionPresentation.AnswerInput)?.Value ?? "";
        var result = await questions.AnswerAsync(questionId, Context.User.Id.ToString(), QuestionNames.Of(Context.User),
            answer, Context.Interaction.Id.ToString());
        await ModifyResponseAsync(message => message.Content = result.Message);
    }
}

/// <summary>
/// Replies to question messages are answers. Runs in the background like <see cref="SwarmMentionGatewayHandler"/>,
/// which leaves replies to question messages to this handler; an explicit <c>@swarm</c> reply to a closed question is
/// handed back to it as an ordinary mention.
/// </summary>
public sealed class QuestionReplyGatewayHandler(GatewayClient client, QuestionService questions,
    SwarmMentionService mentions, ILogger<QuestionReplyGatewayHandler> logger) : IMessageCreateGatewayHandler
{
    public ValueTask HandleAsync(Message message)
    {
        ulong botId = client.Id;
        if (message.Type != MessageType.Reply) return default;
        var reply = DiscordMentionClient.ToMention(message, message.GuildId);
        if (!QuestionService.MayBeAnswer(reply, botId)) return default;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await questions.HandleReplyAsync(reply, botId) == ReplyOutcome.ClosedMention)
                    await mentions.HandleAsync(reply, botId);
            }
            catch (Exception error)
            {
                logger.LogWarning("Could not handle a reply to a question ({MessageId}, {ErrorType}).", reply.Id,
                    error.GetType().Name);
            }
        });
        return default;
    }
}

internal static class QuestionNames
{
    public static string Of(User user) =>
        (user as GuildUser)?.Nickname is { Length: > 0 } nickname ? nickname
        : user.GlobalName is { Length: > 0 } name ? name : user.Username;
}
