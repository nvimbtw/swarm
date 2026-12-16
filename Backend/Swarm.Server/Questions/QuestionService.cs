using DiscordBot.Commands;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;

namespace Swarm.Server.Questions;

/// <summary>Fields of question.ask. SessionId is the asking session, always taken from the connector's attachment.</summary>
public sealed record QuestionAskRequest(Guid SessionId, string? Question = null, string[]? Options = null,
    string? ChannelId = null, string? ReplyToMessageId = null, Guid? RequestId = null);

public sealed class QuestionException(string code) : Exception(code);

/// <summary>
/// How long a question stays open (SWARM_QUESTION_EXPIRY_HOURS or Swarm:QuestionExpiryHours, 1–168, default 24)
/// and how many open questions one session may have.
/// </summary>
public sealed record QuestionOptions(TimeSpan Lifetime, int MaxOpenPerSession = 5, TimeSpan? ReconnectDelay = null)
{
    public static QuestionOptions From(IConfiguration configuration) =>
        new(TimeSpan.FromHours(int.TryParse(configuration["SWARM_QUESTION_EXPIRY_HOURS"] ??
            configuration["Swarm:QuestionExpiryHours"], out var hours) ? Math.Clamp(hours, 1, 168) : 24));
}

/// <summary>What the question message shows. Status is derived from the stored state.</summary>
public sealed record QuestionView(long Id, string AgentName, string Text, IReadOnlyList<string> Options,
    string State, DateTimeOffset ExpiresAt, string? Answer = null, string? AnsweredBy = null, string? Status = null)
{
    public bool Open => State == "open";
}

/// <summary>Posting and re-rendering question messages. Replies to answerers go through <see cref="IMentionDiscord"/>.</summary>
public interface IQuestionDiscord
{
    /// <summary>Posts one quiet question message with its buttons and returns its ID.</summary>
    Task<ulong> PostAsync(ChatChannel channel, AgentAttribution agent, QuestionView view, ulong? replyTo,
        CancellationToken ct);

    /// <summary>Re-renders the question message: the answer and who gave it, its state, and disabled buttons.</summary>
    Task UpdateAsync(ulong channelId, ulong messageId, QuestionView view, CancellationToken ct);
}

/// <summary>What the person who tried to answer is told (ephemerally for buttons, as a quiet reply otherwise).</summary>
public sealed record AnswerResult(bool Accepted, string Message);

public enum ReplyOutcome
{
    /// <summary>Not a reply to a question message.</summary>
    NotAQuestion,
    /// <summary>Taken as an answer attempt; the person was told the outcome.</summary>
    Handled,
    /// <summary>An explicit <c>@swarm</c> reply to a closed question: an ordinary mention, for SwarmMentionService.</summary>
    ClosedMention
}

/// <summary>
/// Ask-and-wait: an agent posts a question in Discord and ends its turn. The first answer from someone allowed to
/// prompt that agent (a quick-answer button, the "Answer…" modal, or a reply to the question message) is stored and
/// delivered to the agent as a new queued prompt through <see cref="AgentRouter"/>, so its follow-up result is posted
/// under the question like any other result. An answer to an offline agent stays stored and is delivered when the
/// session registers again. Questions expire and each session may have a few open at once.
/// </summary>
public sealed class QuestionService(SessionRegistry registry, AgentRouter router, QuestionRepository data,
    IDiscordChat chat, IQuestionDiscord discord, IMentionDiscord replies, ProjectAgentChannel agentsChannel,
    QuestionOptions options, TimeProvider clock, ILogger<QuestionService> logger)
{
    public const int MaxQuestion = 1500, MaxAnswer = 1500, MaxOptions = 5, MaxOptionLength = 80;
    private const int MaxPrompt = 4000;

    private readonly SemaphoreSlim _admission = new(1, 1);
    // One delivery at a time, so a reconnect and a fresh answer can never deliver the same answer twice.
    private readonly SemaphoreSlim _delivery = new(1, 1);

    public async Task<object> AskAsync(Guid connectionId, QuestionAskRequest request, CancellationToken ct)
    {
        var session = registry.FindConnected(connectionId, request.SessionId)
            ?? throw new QuestionException("session_unavailable_or_not_allowed");
        // The answer comes back as a prompt, so the session must accept Discord prompts.
        if (!SessionRegistry.IsControllable(session)) throw new QuestionException("questions_need_prompt_delivery");
        string text = request.Question?.Trim() ?? "";
        if (text.Length is 0 or > MaxQuestion) throw new QuestionException("invalid_question");
        var choices = (request.Options ?? []).Select(x => x?.Trim() ?? "").ToArray();
        if (choices.Length > MaxOptions || choices.Any(x => x.Length is 0 or > MaxOptionLength || x.Any(char.IsControl)) ||
            choices.Distinct(StringComparer.OrdinalIgnoreCase).Count() != choices.Length)
            throw new QuestionException("invalid_options");
        ulong? replyTo = request.ReplyToMessageId is null ? null : ParseId(request.ReplyToMessageId);

        // The request being handled: the one named, else the oldest in flight (the one the harness runs first).
        var inFlight = router.InFlight(session.SessionId);
        var handling = request.RequestId is { } given
            ? inFlight.FirstOrDefault(x => x.RequestId == given) ?? throw new QuestionException("request_not_active")
            : inFlight.FirstOrDefault();
        ulong channelId = request.ChannelId is not null ? ParseId(request.ChannelId)
            : handling is { ChannelId: not 0 } ? handling.ChannelId
            : await agentsChannel.ResolveAsync(session.ProjectId, ct);
        if (channelId == 0) throw new QuestionException("no_channel_for_question");
        // The owner must be able to post there, exactly as for discord_send_message.
        var channel = await chat.GetChannelAsync(session.Identity.OwnerId, channelId, write: true, ct);

        var now = clock.GetUtcNow();
        var expires = now + options.Lifetime;
        long id;
        await _admission.WaitAsync(ct);
        try
        {
            if (await data.CountOpenAsync(session.SessionId, now, ct) >= options.MaxOpenPerSession)
                throw new QuestionException("too_many_open_questions");
            id = await data.CreateAsync(session.SessionId, handling?.RequestId, channelId, text, choices, now, expires, ct);
        }
        finally { _admission.Release(); }

        ulong messageId;
        try
        {
            if (registry.FindConnected(connectionId, session.SessionId) != session)
                throw new QuestionException("session_unavailable_or_not_allowed");
            messageId = await discord.PostAsync(channel, AgentAttribution.FromSession(session),
                new(id, session.Name, text, choices, "open", expires), replyTo, ct);
        }
        catch
        {
            // Nothing can answer a question without a message.
            await data.DeleteAsync(id, CancellationToken.None);
            throw;
        }
        await data.SetMessageAsync(id, messageId, CancellationToken.None);
        return new
        {
            questionId = id,
            status = "open",
            channelId = channel.Id,
            messageId = messageId.ToString(),
            url = $"https://discord.com/channels/{channel.GuildId}/{channel.Id}/{messageId}",
            requestId = handling?.RequestId,
            expiresAt = expires,
            next = "End your turn now. The first answer arrives later as a new Swarm prompt that names this question ID."
        };
    }

    /// <summary>Whether <paramref name="userId"/> may answer now; checked before the answer modal opens.</summary>
    public async Task<AnswerResult> CanAnswerAsync(long id, string userId, CancellationToken ct = default)
    {
        var question = await data.GetAsync(id, ct);
        if (await ClosedAsync(question, ct) is { } closed) return new(false, closed);
        return await RefusalAsync(userId, question!, ct) is { } refusal ? new(false, refusal) : new(true, "");
    }

    /// <summary>A quick-answer button: the option's text is the answer.</summary>
    public async Task<AnswerResult> AnswerOptionAsync(long id, int index, string userId, string userName,
        string reference, CancellationToken ct = default)
    {
        var question = await data.GetAsync(id, ct);
        if (question is not null && (index < 0 || index >= question.Options.Count))
            return new(false, "That option no longer exists.");
        return await AnswerAsync(id, userId, userName, question?.Options[index] ?? "", reference, ct);
    }

    public async Task<AnswerResult> AnswerAsync(long id, string userId, string userName, string answer,
        string reference, CancellationToken ct = default)
    {
        answer = answer.Trim();
        var question = await data.GetAsync(id, ct);
        if (await ClosedAsync(question, ct) is { } closed) return new(false, closed);
        if (await RefusalAsync(userId, question!, ct) is { } refusal) return new(false, refusal);
        if (answer.Length == 0) return new(false, "Your answer is empty.");
        if (answer.Length > MaxAnswer)
            return new(false, $"Answers are limited to {MaxAnswer:N0} characters. Shorten it and answer again.");
        if (!await data.TryAnswerAsync(id, userId, Clean(userName, 80), answer, reference, clock.GetUtcNow(), ct))
            return new(false, await ClosedAsync(await data.GetAsync(id, ct), ct) ?? "This question is no longer open.");
        return new(true, await DeliverAsync(id, ct));
    }

    /// <summary>Whether a message replies to a question message (for the @swarm handler, which leaves those alone).</summary>
    public async Task<bool> IsQuestionMessageAsync(ulong messageId, CancellationToken ct = default) =>
        await data.FindByMessageAsync(messageId, ct) is not null;

    /// <summary>Cheap pre-check before any database work: a person's reply to (possibly) one of the bot's messages.</summary>
    public static bool MayBeAnswer(MentionMessage message, ulong botId) =>
        message.GuildId is not null && !message.AuthorIsBot && !message.IsWebhook && message.AuthorId != botId &&
        message.ReplyToMessageId is not null && (message.ReplyTo is null || message.ReplyTo.AuthorId == botId);

    /// <summary>
    /// A Discord reply to a question message is an answer. Discord includes the text of a reply that pings the bot
    /// (the default for replies) without the Message Content intent; an unreadable reply is pointed at the button.
    /// </summary>
    public async Task<ReplyOutcome> HandleReplyAsync(MentionMessage message, ulong botId, CancellationToken ct = default)
    {
        if (!MayBeAnswer(message, botId)) return ReplyOutcome.NotAQuestion;
        var question = await data.FindByMessageAsync(message.ReplyToMessageId!.Value, ct);
        if (question is null) return ReplyOutcome.NotAQuestion;
        if (SwarmMentionService.IsMention(message, botId) && !question.IsOpenAt(clock.GetUtcNow()))
            return ReplyOutcome.ClosedMention;

        var text = SwarmMentionService.StripMention(message.Content, botId);
        if (message.Attachments.Count > 0)
            text = (text + "\n\nAttachments:" + string.Concat(message.Attachments.Select(a => $"\n- {a.FileName}: {a.Url}"))).Trim();
        var result = text.Length == 0 && question.State == "open"
            ? new AnswerResult(false, "I couldn't read that reply. Discord only shows me replies that ping me, so keep " +
                "the reply mention on, or use the **Answer…** button on the question.")
            : await AnswerAsync(question.Id, message.AuthorId.ToString(), message.AuthorName, text,
                message.Id.ToString(), ct);
        try { await replies.ReplyAsync(message.ChannelId, message.Id, result.Message, null, ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogInformation("Could not reply to question answer {MessageId} ({ErrorType}).", message.Id,
                error.GetType().Name);
        }
        return ReplyOutcome.Handled;
    }

    /// <summary>Delivers answers stored while the session was offline. Called when the session registers.</summary>
    public async Task DeliverPendingAsync(Guid sessionId, CancellationToken ct = default)
    {
        foreach (var question in await data.PendingAsync(sessionId, ct))
            await DeliverAsync(question.Id, ct);
    }

    /// <summary>Starts <see cref="DeliverPendingAsync"/> off the socket loop, after the connector settles.</summary>
    public void DeliverPendingSoon(Guid sessionId) => _ = Task.Run(async () =>
    {
        try
        {
            await Task.Delay(options.ReconnectDelay ?? TimeSpan.FromSeconds(2));
            await DeliverPendingAsync(sessionId);
        }
        catch (Exception error)
        {
            logger.LogWarning("Could not deliver stored answers to session {SessionId} ({ErrorType}).", sessionId,
                error.GetType().Name);
        }
    });

    /// <summary>Marks open questions past their expiry as expired and disables their buttons.</summary>
    public async Task ExpireDueAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        foreach (var question in await data.DueAsync(now, ct))
            if (await data.ExpireAsync(question.Id, now, ct))
                await RefreshAsync(question.Id, ct);
    }

    private async Task<string> DeliverAsync(long id, CancellationToken ct)
    {
        string message;
        await _delivery.WaitAsync(ct);
        try
        {
            var question = await data.GetAsync(id, ct);
            if (question is not { State: "answered" }) return "This answer was already delivered.";
            string agent = await AgentNameAsync(question.SessionId, ct);
            if (!registry.IsRegistered(question.SessionId))
                message = $"`{agent}` is offline. Your answer is saved and will be delivered when it reconnects.";
            else
            {
                try
                {
                    var reply = await router.SubmitAsync(
                        new AgentDestination(question.AnsweredById!, question.ChannelId, PromptMessageId: question.MessageId),
                        new AgentRequest(question.SessionId, Prompt(question), "queue", Kind: "answer",
                            QuestionId: question.Id), ct);
                    if (reply.Status is "queued" or "injected")
                    {
                        await data.SetDeliveredAsync(id, "delivered", reply.RequestId, CancellationToken.None);
                        message = $"Sent your answer to `{agent}`. Its reply will be posted under the question.";
                    }
                    else if (reply.Status == "unknown")
                    {
                        await data.SetDeliveredAsync(id, "delivery_unknown", reply.RequestId, CancellationToken.None);
                        message = UnknownDelivery(agent);
                    }
                    else message = Undelivered(agent, reply.Error ?? reply.Status);
                }
                catch (AgentRequestException error) when (error.Message is
                    "delivery_unknown_check_local_conversation" or "connection_lost_delivery_unknown")
                {
                    await data.SetDeliveredAsync(id, "delivery_unknown", null, CancellationToken.None);
                    message = UnknownDelivery(agent);
                }
                catch (AgentRequestException error)
                {
                    message = registry.IsRegistered(question.SessionId)
                        ? Undelivered(agent, error.Message)
                        : $"`{agent}` went offline. Your answer is saved and will be delivered when it reconnects.";
                }
            }
        }
        finally { _delivery.Release(); }
        await RefreshAsync(id, ct);
        return message;

        static string UnknownDelivery(string agent) =>
            $"Your answer was sent to `{agent}`, but delivery couldn't be confirmed. Ask its owner to check the " +
            "conversation; Swarm won't send it again.";
        static string Undelivered(string agent, string code) =>
            $"Your answer is saved, but `{agent}` didn't accept it (`{code}`). Swarm tries again when it reconnects.";
    }

    /// <summary>Null when the question can still be answered; otherwise why not.</summary>
    private async Task<string?> ClosedAsync(QuestionRecord? question, CancellationToken ct)
    {
        if (question is null || question.MessageId is null) return "This question no longer exists.";
        if (question.State == "open" && !question.IsOpenAt(clock.GetUtcNow()))
        {
            if (await data.ExpireAsync(question.Id, clock.GetUtcNow(), ct)) await RefreshAsync(question.Id, ct);
            return "This question expired without an answer.";
        }
        return question.State switch
        {
            "open" => null,
            "expired" => "This question expired without an answer.",
            _ => $"This question was already answered by {Clean(question.AnsweredByName ?? "someone", 80)}."
        };
    }

    /// <summary>Only people allowed to prompt the asking session may answer; checked on the stored session when offline.</summary>
    private async Task<string?> RefusalAsync(string userId, QuestionRecord question, CancellationToken ct)
    {
        var live = registry.Find(question.SessionId);
        var stored = live is null ? await data.GetStoredSessionAsync(question.SessionId, ct) : null;
        bool allowed = live is not null
            ? (await registry.CheckAccessAsync(userId, question.SessionId, ct)).Allowed
            : stored is not null && await registry.CouldPromptAsync(userId, stored, ct);
        return allowed ? null
            : $"You can't answer this question: only people who may prompt `{Clean(live?.Name ?? stored?.Name ?? "this agent", 80)}` can.";
    }

    private async Task RefreshAsync(long id, CancellationToken ct)
    {
        var question = await data.GetAsync(id, ct);
        if (question?.MessageId is not { } messageId) return;
        try { await discord.UpdateAsync(question.ChannelId, messageId, await ViewAsync(question, ct), ct); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogInformation("Could not update question message {QuestionId} ({ErrorType}).", id,
                error.GetType().Name);
        }
    }

    private async Task<QuestionView> ViewAsync(QuestionRecord question, CancellationToken ct)
    {
        string agent = await AgentNameAsync(question.SessionId, ct);
        string? status = question.State switch
        {
            "answered" => $"Saved; not delivered yet. Swarm delivers it when `{agent}` reconnects.",
            "delivered" => $"Delivered to `{agent}`.",
            "delivery_unknown" => "Sent, but delivery couldn't be confirmed. Check the agent's conversation.",
            "expired" => "Expired without an answer.",
            _ => null
        };
        return new(question.Id, agent, question.Text, question.Options, question.State, question.ExpiresAt,
            question.Answer, question.AnsweredByName is { } name ? Clean(name, 80) : null, status);
    }

    private async Task<string> AgentNameAsync(Guid sessionId, CancellationToken ct) =>
        registry.Find(sessionId)?.Name ?? (await data.GetStoredSessionAsync(sessionId, ct))?.Name ?? "agent";

    /// <summary>The prompt that wakes the agent: the answer first, then the original question, within 4,000 characters.</summary>
    public static string Prompt(QuestionRecord question)
    {
        string head = $"[Swarm answer to question {question.Id} from {Clean(question.AnsweredByName ?? "a teammate", 80)}] " +
            question.Answer + "\n\n" +
            $"Your question (Discord channel/thread {question.ChannelId}, message {question.MessageId}):\n";
        string tail = (question.Options.Count == 0 ? "" : "\nOptions you offered: " + string.Join(" | ", question.Options)) +
            "\nContinue the work this question was about.";
        string text = question.Text;
        string Quote(string value) => "> " + value.Replace("\n", "\n> ");
        while (head.Length + Quote(text).Length + tail.Length > MaxPrompt && text.Length > 1)
        {
            int length = text.Length * 9 / 10;
            if (char.IsHighSurrogate(text[length - 1])) length--;
            text = text[..length].TrimEnd('…') + "…";
        }
        return head + Quote(text) + tail;
    }

    private static string Clean(string value, int max)
    {
        var text = string.Concat(value.Where(c => !char.IsControl(c))).Replace("`", "'");
        return text.Length <= max ? text : text[..max];
    }

    private static ulong ParseId(string value) => value is { Length: > 0 and <= 20 } &&
        value.All(char.IsAsciiDigit) && ulong.TryParse(value, out var id) && id != 0
            ? id : throw new QuestionException("invalid_discord_id");
}

/// <summary>Expires unanswered questions about once a minute.</summary>
public sealed class QuestionExpiryWorker(QuestionService questions, ILogger<QuestionExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try { await questions.ExpireDueAsync(stoppingToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning("Could not expire questions ({ErrorType}).", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
