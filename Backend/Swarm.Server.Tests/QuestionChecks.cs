using System.Collections.Concurrent;
using System.Text.Json;
using DiscordBot.Commands;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ComponentInteractions;
using NetCord.Hosting.Services.ComponentInteractions;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;
using Swarm.Server.Questions;

/// <summary>Ask-and-wait questions against fake Discord and an in-process connector; never contacts Discord.</summary>
static class QuestionChecks
{
    const ulong Bot = 1000, Owner = 1, Member = 2, Outsider = 3;
    const ulong Thread = 222, Denied = 999;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        await MigrationAsync();
        ComponentChecks();

        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "10",
                ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
                ["Workspace:Projects:0:MemberDiscordIds:0"] = Owner.ToString(),
                ["Workspace:Projects:0:MemberDiscordIds:1"] = Member.ToString(),
                // Provisioned without a Discord category: no #agents channel can exist.
                ["Workspace:Projects:1:Key"] = "beta", ["Workspace:Projects:1:GuildId"] = "11",
                ["Workspace:Projects:1:MemberDiscordIds:0"] = Owner.ToString()
            }).Build());

        var clock = new TestClock();
        var registry = new SessionRegistry(new SessionRepository(database));
        var sink = new TestAgentSink();
        var router = new AgentRouter(registry, sink, new WorkRequestRepository(database));
        var submitted = new ConcurrentQueue<JsonElement>();
        string replyStatus = "queued";
        var connection = Guid.NewGuid();
        router.Connect(connection, async (message, _) =>
        {
            var payload = JsonSerializer.SerializeToElement(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .GetProperty("payload");
            submitted.Enqueue(payload.Clone());
            await router.AcceptAsync(connection, "agent.reply", JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(),
                sessionId = payload.GetProperty("sessionId").GetGuid(), status = replyStatus
            }));
        }, () => true);

        var chat = new QuestionChat();
        var discord = new FakeQuestionDiscord();
        var replies = new FakeReplies();
        var issueDiscord = new FakeIssueDiscord();
        var agentsChannel = new ProjectAgentChannel(database, issueDiscord, NullLogger<ProjectAgentChannel>.Instance);
        var data = new QuestionRepository(database);
        var questions = new QuestionService(registry, router, data, chat, discord, replies, agentsChannel,
            new QuestionOptions(TimeSpan.FromHours(24), ReconnectDelay: TimeSpan.Zero), clock,
            NullLogger<QuestionService>.Instance);

        var owner = new InstallationIdentity(Owner.ToString(), "owner-machine", "Owner laptop");
        var swarm = new SessionRegistration(Guid.NewGuid(), "Builder", "alpha", "codex", "swarm", true);
        var solo = swarm with { SessionId = Guid.NewGuid(), Name = "Private", Mode = "solo" };
        var metadata = swarm with { SessionId = Guid.NewGuid(), Name = "Metadata", Control = false };
        var noCategory = swarm with { SessionId = Guid.NewGuid(), Name = "Beta", ProjectId = "beta" };
        foreach (var registration in new[] { swarm, solo, metadata, noCategory })
            await registry.RegisterAsync(connection, owner, registration);

        async Task<JsonElement> Ask(SessionRegistration session, string question, string[]? options = null,
            string? channel = null, Guid? request = null) =>
            JsonSerializer.SerializeToElement(await questions.AskAsync(connection,
                new(session.SessionId, question, options, channel, null, request), default),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        async Task<string> AskError(SessionRegistration session, string question, string[]? options = null,
            string? channel = null, Guid? request = null)
        {
            try { await Ask(session, question, options, channel, request); return "none"; }
            catch (Exception error) when (error is QuestionException or ChatException) { return error.Message; }
        }

        // Ask while handling a Discord request: posted quietly in that request's thread, linked to the request.
        var handled = await router.SubmitAsync(new(Member.ToString(), Thread, PromptMessageId: 4242),
            new(swarm.SessionId, "Build the login page"));
        submitted.Clear();
        var asked = await Ask(swarm, "Should the login page use OAuth or passwords?", ["OAuth", "Passwords"]);
        long first = asked.GetProperty("questionId").GetInt64();
        Check(asked.GetProperty("channelId").GetString() == Thread.ToString() &&
            asked.GetProperty("requestId").GetGuid() == handled.RequestId &&
            asked.GetProperty("status").GetString() == "open" &&
            asked.GetProperty("next").GetString()!.Contains("End your turn"),
            "A question defaults to the channel/thread of the request being handled");
        var posted = discord.Posts.Single();
        Check(posted.Channel.Id == Thread.ToString() && posted.View is { State: "open", AgentName: "Builder" } &&
            posted.View.Options.SequenceEqual(["OAuth", "Passwords"]) && posted.Agent.SessionId == swarm.SessionId &&
            asked.GetProperty("messageId").GetString() == posted.MessageId.ToString(),
            "The question is posted once with its options and the session's attribution");
        Check(await Scalar(database, $"SELECT RequestID FROM Question WHERE ID={first}") is string request &&
            request == handled.RequestId.ToString(), "The question records the request it was asked from");
        Check(await questions.IsQuestionMessageAsync(posted.MessageId) && !await questions.IsQuestionMessageAsync(4242),
            "Question messages are recognised by their message ID");

        // Validation and refusals before anything is posted.
        Check(await AskError(swarm, "   ") == "invalid_question", "Empty questions are refused");
        Check(await AskError(swarm, "Pick", ["a", "A"]) == "invalid_options", "Duplicate options are refused");
        Check(await AskError(swarm, "Pick", ["1", "2", "3", "4", "5", "6"]) == "invalid_options", "At most five options");
        Check(await AskError(metadata, "Hello?") == "questions_need_prompt_delivery",
            "A session that can't receive prompts can't wait for an answer");
        Check(await AskError(swarm, "Here?", channel: Denied.ToString()) == "discord_access_denied",
            "The owner must be able to post in the chosen channel");
        Check(await AskError(swarm, "Which?", request: Guid.NewGuid()) == "request_not_active",
            "An explicit request ID must be one the session is handling");
        Check(discord.Posts.Count == 1, "Refused questions post nothing");

        // Only people who may prompt the session can answer; others are refused privately.
        Check(!(await questions.CanAnswerAsync(first, Outsider.ToString())).Accepted,
            "A non-member can't open the answer form");
        var refused = await questions.AnswerOptionAsync(first, 0, Outsider.ToString(), "Olly", "i-1");
        Check(!refused.Accepted && refused.Message.Contains("can't answer") && submitted.IsEmpty,
            "A non-member's button click is refused and nothing reaches the agent");
        Check((await questions.CanAnswerAsync(first, Member.ToString())).Accepted, "A project member may answer");

        // A member clicks an option: recorded, delivered as a queued "answer" prompt, message re-rendered.
        var answered = await questions.AnswerOptionAsync(first, 1, Member.ToString(), "Ana", "interaction-1");
        Check(answered.Accepted && answered.Message.Contains("Sent your answer"), "The first answer is accepted");
        var delivered = submitted.Single();
        string prompt = delivered.GetProperty("prompt").GetString()!;
        Check(delivered.GetProperty("sessionId").GetGuid() == swarm.SessionId &&
            delivered.GetProperty("senderId").GetString() == Member.ToString() &&
            delivered.GetProperty("requestKind").GetString() == "answer" &&
            delivered.GetProperty("questionId").GetInt64() == first &&
            delivered.GetProperty("channelId").GetString() == Thread.ToString() &&
            delivered.GetProperty("promptMessageId").GetString() == posted.MessageId.ToString(),
            "The answer is queued as the answerer, in the question's thread, replying to the question");
        Check(prompt.StartsWith($"[Swarm answer to question {first} from Ana] Passwords") &&
            prompt.Contains("> Should the login page use OAuth or passwords?") && prompt.Contains("OAuth | Passwords"),
            "The answer prompt names the question and includes it");
        Check(discord.Updates.Last() is { View: { State: "delivered", Answer: "Passwords", AnsweredBy: "Ana" } },
            "The question message shows the answer, who answered, and that it was delivered");
        Check(await Scalar(database, $"SELECT AnsweredByMemberID IS NOT NULL AND AnswerReference='interaction-1' AND " +
            $"AnswerRequestID IS NOT NULL AND AnsweredAt IS NOT NULL FROM Question WHERE ID={first}") is 1L,
            "The answer is recorded with member, reference, delivering request and time");
        Check(await Scalar(database, "SELECT Kind FROM WorkRequest WHERE ID=" +
            $"'{delivered.GetProperty("requestId").GetString()}'") is "agent.answer", "The delivery is an agent.answer request");

        // First answer wins: later answers by button, modal or reply are refused.
        submitted.Clear();
        var late = await questions.AnswerAsync(first, Owner.ToString(), "Owner", "OAuth", "interaction-2");
        Check(!late.Accepted && late.Message.Contains("already answered by Ana") && submitted.IsEmpty,
            "A second answer is refused");

        // Concurrent answers: exactly one is delivered.
        var race = (await Ask(swarm, "Ship today?", ["Yes", "No"])).GetProperty("questionId").GetInt64();
        submitted.Clear();
        var results = await Task.WhenAll(
            questions.AnswerOptionAsync(race, 0, Member.ToString(), "Ana", "a"),
            questions.AnswerOptionAsync(race, 1, Owner.ToString(), "Owner", "b"),
            questions.AnswerAsync(race, Member.ToString(), "Ana", "maybe", "c"));
        Check(results.Count(x => x.Accepted) == 1 && submitted.Count == 1, "Concurrent answers deliver exactly one");

        // The modal answer (free text) and its length limit.
        var free = (await Ask(swarm, "What should the button say?")).GetProperty("questionId").GetInt64();
        Check(!(await questions.AnswerAsync(free, Member.ToString(), "Ana", new string('x', 1501), "m")).Accepted,
            "Over-long answers are refused");
        submitted.Clear();
        Check((await questions.AnswerAsync(free, Member.ToString(), "Ana", "  Sign in  ", "modal-1")).Accepted &&
            submitted.Single().GetProperty("prompt").GetString()!.Contains("from Ana] Sign in\n"),
            "A typed answer is trimmed and delivered");

        // Replies to the question message.
        var byReply = (await Ask(swarm, "Which database?")).GetProperty("questionId").GetInt64();
        ulong replyQuestionMessage = discord.Posts.Last().MessageId;
        var questionPost = Mention(10, Bot, "", bot: true);
        submitted.Clear();
        Check(await questions.HandleReplyAsync(Mention(11, Member, "hello", replyTo: 4242), Bot) == ReplyOutcome.NotAQuestion,
            "A reply to another message is not an answer");
        Check(await questions.HandleReplyAsync(Mention(12, Outsider, "Postgres", replyTo: replyQuestionMessage,
            replied: questionPost), Bot) == ReplyOutcome.Handled && replies.Last.Contains("can't answer") && submitted.IsEmpty,
            "A non-member's reply is refused with a quiet reply");
        Check(await questions.HandleReplyAsync(Mention(13, Member, "", replyTo: replyQuestionMessage), Bot) ==
            ReplyOutcome.Handled && replies.Last.Contains("Answer…") && submitted.IsEmpty,
            "An unreadable reply points at the Answer… button");
        Check(await questions.HandleReplyAsync(Mention(14, Member, $"<@{Bot}> SQLite, it's local",
            replyTo: replyQuestionMessage), Bot) == ReplyOutcome.Handled && replies.Last.Contains("Sent your answer") &&
            submitted.Single().GetProperty("prompt").GetString()!.Contains("] SQLite, it's local"),
            "A member's reply (mention stripped) is the answer");
        Check(await questions.HandleReplyAsync(Mention(15, Owner, "Postgres!", replyTo: replyQuestionMessage), Bot) ==
            ReplyOutcome.Handled && replies.Last.Contains("already answered"), "A later reply is told it was answered");
        Check(await questions.HandleReplyAsync(Mention(16, Owner, $"<@{Bot}> why SQLite?",
            replyTo: replyQuestionMessage), Bot) == ReplyOutcome.ClosedMention,
            "An explicit @swarm reply to a closed question is left to the mention handler");
        Check(await Scalar(database, $"SELECT AnswerReference FROM Question WHERE ID={byReply}") is "14",
            "A reply answer references the reply message");

        // Open-question limit per session.
        var limited = new List<long>();
        for (int i = 0; i < 5; i++) limited.Add((await Ask(swarm, $"Question {i}")).GetProperty("questionId").GetInt64());
        Check(await AskError(swarm, "One too many") == "too_many_open_questions", "A session may have five open questions");

        // Expiry: buttons disabled, answers refused, and the slot frees up.
        clock.Now = clock.Now.AddHours(25);
        await questions.ExpireDueAsync();
        Check(discord.Updates.Count(x => x.View.State == "expired") == 5, "Due questions expire and are re-rendered");
        Check((await questions.AnswerAsync(limited[0], Member.ToString(), "Ana", "late", "x")).Message.Contains("expired"),
            "An expired question can't be answered");
        Check(await AskError(swarm, "Fresh question") == "none", "Expired questions no longer count against the limit");

        // Local work (no Swarm request in flight): the project's #agents channel, else an error.
        await router.AcceptAsync(connection, "agent.event", JsonSerializer.SerializeToElement(new
        {
            requestId = handled.RequestId, sessionId = swarm.SessionId, status = "completed", output = "done"
        }));
        foreach (var x in router.InFlight(swarm.SessionId))
            await router.AcceptAsync(connection, "agent.event", JsonSerializer.SerializeToElement(new
            { requestId = x.RequestId, sessionId = swarm.SessionId, status = "completed" }));
        var local = await Ask(swarm, "Anyone know the staging password policy?");
        ulong agents = ulong.Parse(local.GetProperty("channelId").GetString()!);
        Check(issueDiscord.Channels[agents] is { Name: "agents", Kind: IssueChannelKind.Text } &&
            local.GetProperty("requestId").ValueKind == JsonValueKind.Null,
            "A question from local work goes to the project's #agents channel");
        Check(await AskError(noCategory, "Where does this go?") == "no_channel_for_question",
            "Without a request channel or #agents the question is refused");

        // Offline session: the answer is saved, the answerer told, and it's delivered on reconnect.
        var offline = (await Ask(swarm, "Rename the module?", ["Yes", "No"])).GetProperty("questionId").GetInt64();
        await registry.RemoveOwnedAsync(Owner.ToString(), swarm.SessionId);
        submitted.Clear();
        Check(!(await questions.CanAnswerAsync(offline, Outsider.ToString())).Accepted,
            "Offline sessions still check who may answer (stored session)");
        var saved = await questions.AnswerOptionAsync(offline, 0, Member.ToString(), "Ana", "i-off");
        Check(saved.Accepted && saved.Message.Contains("offline") && saved.Message.Contains("reconnects") && submitted.IsEmpty,
            "Answering an offline agent saves the answer and says when it will arrive");
        Check(discord.Updates.Last().View is { State: "answered", Answer: "Yes" } view && view.Status!.Contains("reconnects"),
            "The question message says the answer is waiting for the agent");
        await registry.RegisterAsync(connection, owner, swarm);
        await questions.DeliverPendingAsync(swarm.SessionId);
        Check(submitted.Single().GetProperty("prompt").GetString()!.StartsWith($"[Swarm answer to question {offline} from Ana] Yes") &&
            discord.Updates.Last().View.State == "delivered", "The stored answer is delivered when the session reconnects");
        submitted.Clear();
        await questions.DeliverPendingAsync(swarm.SessionId);
        Check(submitted.IsEmpty, "A delivered answer is never sent twice");

        // A connector that refuses the prompt keeps the answer for the next reconnect.
        var refusedDelivery = (await Ask(swarm, "Retry later?")).GetProperty("questionId").GetInt64();
        replyStatus = "failed";
        var kept = await questions.AnswerAsync(refusedDelivery, Owner.ToString(), "Owner", "Yes", "r");
        Check(kept.Accepted && kept.Message.Contains("didn't accept it") &&
            (await data.GetAsync(refusedDelivery, default))!.State == "answered", "A refused delivery keeps the answer");
        replyStatus = "queued";
        await questions.DeliverPendingAsync(swarm.SessionId);
        Check((await data.GetAsync(refusedDelivery, default))!.State == "delivered", "It is delivered on the next try");

        // Solo sessions: only the owner may answer.
        var soloQuestion = (await Ask(solo, "Solo question", channel: Thread.ToString())).GetProperty("questionId").GetInt64();
        Check(!(await questions.CanAnswerAsync(soloQuestion, Member.ToString())).Accepted &&
            (await questions.CanAnswerAsync(soloQuestion, Owner.ToString())).Accepted,
            "A Solo session's questions are answered by its owner only");

        // A failed Discord post leaves no question behind.
        discord.Fail = true;
        bool failed = false;
        try { await Ask(swarm, "Will this post?"); } catch (HttpRequestException) { failed = true; }
        discord.Fail = false;
        Check(failed && await Scalar(database, "SELECT COUNT(*) FROM Question WHERE Text='Will this post?'") is 0L,
            "A question whose message was never posted is removed");

        Console.WriteLine("Ask-and-wait question checks passed.");
    }

    /// <summary>The old placeholder Question table is rebuilt in place, keeping its rows.</summary>
    static async Task MigrationAsync()
    {
        using var fixture = new TestDatabase();
        await new CreateDatabase(fixture.Database).InitializeAsync();
        await using (var connection = fixture.Database.CreateConnection())
        {
            // What every database before ask-and-wait has: the placeholder table, here with one row.
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE Question;
                CREATE TABLE Question (
                    ID INTEGER PRIMARY KEY, RequestID TEXT NOT NULL REFERENCES WorkRequest(ID),
                    ThreadID INTEGER NOT NULL REFERENCES Thread(ID), DiscordMessageID TEXT UNIQUE,
                    Text TEXT NOT NULL, State TEXT NOT NULL, AnsweredByMemberID INTEGER REFERENCES Member(ID),
                    AnswerReference TEXT, CreatedAt TEXT NOT NULL, AnsweredAt TEXT);
                INSERT INTO "User" (ID, DiscordUserID, Name) VALUES (1, 'u', 'U');
                INSERT INTO Server (ID, DiscordGuildID, Name) VALUES (1, 'g', 'G');
                INSERT INTO Machine (ID, OwnerUserID, ClientMachineKey, Name) VALUES (1, 1, 'm', 'M');
                INSERT INTO Harness (ID, Name) VALUES (1, 'codex');
                INSERT INTO Session (ID, OwnerUserID, MachineID, HarnessID, SessionName, ProjectId, Control,
                    WorkspacePath, Mode, ConnectionState, ActivityState)
                VALUES ('s', 1, 1, 1, 'S', 'p', 0, '', 'solo', 'disconnected', 'idle');
                INSERT INTO WorkRequest (ID, TargetSessionID, RequesterUserID, Kind, DeliveryMode, Prompt, Status)
                VALUES ('r', 's', 1, 'agent.submit', 'queue', 'P', 'completed');
                INSERT INTO Project (ID, ServerID, Key, Name) VALUES (1, 1, 'p', 'P');
                INSERT INTO Channel (ID, ProjectID, DiscordChannelID, Name, Type) VALUES (1, 1, '10', 'c', 'text');
                INSERT INTO Thread (ID, ChannelID, DiscordThreadID, Title, CreatedAt) VALUES (1, 1, '11', 'T', 'now');
                INSERT INTO Question (RequestID, ThreadID, Text, State, CreatedAt) VALUES ('r', 1, 'Old?', 'open', 'now');
                """;
            await command.ExecuteNonQueryAsync();
        }
        await new CreateDatabase(fixture.Database).InitializeAsync();
        await new CreateDatabase(fixture.Database).InitializeAsync(); // Idempotent.
        await using (var connection = fixture.Database.CreateConnection())
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT name, \"notnull\" FROM pragma_table_info('Question');";
            var columns = new Dictionary<string, long>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns[reader.GetString(0)] = reader.GetInt64(1);
            Check(columns["SessionID"] == 1 && columns["RequestID"] == 0 && columns["ThreadID"] == 0 &&
                columns["DiscordChannelID"] == 1 && columns["ExpiresAt"] == 1 && columns.ContainsKey("Answer") &&
                columns.ContainsKey("AnsweredByUserID") && columns.ContainsKey("AnswerRequestID") &&
                columns.ContainsKey("Options"), "The Question table is rebuilt with the ask-and-wait columns");
            reader.Close();
            command.CommandText = "SELECT SessionID || '|' || DiscordChannelID || '|' || Text FROM Question;";
            Check(await command.ExecuteScalarAsync() is "s|11|Old?", "Old question rows keep their session, channel and text");
        }
    }

    /// <summary>Custom IDs, disabled buttons and module discovery for the NetCord component handlers.</summary>
    static void ComponentChecks()
    {
        var open = new QuestionView(7, "Builder", "Pick one", ["A", "B"], "open", DateTimeOffset.UtcNow.AddHours(1));
        var rows = QuestionPresentation.Components(open).Cast<ActionRowProperties>().ToArray();
        var buttons = rows.SelectMany(row => row.Components).Cast<ButtonProperties>().ToArray();
        Check(rows.Length == 2 && buttons.Select(b => b.CustomId).SequenceEqual(["swarm-q:7:0", "swarm-q:7:1", "swarm-q-answer:7"]) &&
            buttons.All(b => !b.Disabled), "Open questions offer option buttons and Answer…");
        var closed = QuestionPresentation.Components(open with { State = "delivered" }).Cast<ActionRowProperties>()
            .SelectMany(row => row.Components).Cast<ButtonProperties>();
        Check(closed.All(b => b.Disabled), "Answered questions keep their buttons, disabled");
        Check(QuestionPresentation.Components(open with { Options = [] }).Count == 1, "Without options only Answer… remains");
        Check(QuestionPresentation.Modal(7).CustomId == "swarm-q-modal:7", "The modal carries the question ID");

        // The production wiring: AddComponentInteractions, then the host adds modules from the commands' assembly.
        var builder = Host.CreateApplicationBuilder();
        builder.Services
            .AddComponentInteractions<ButtonInteraction, ButtonInteractionContext>()
            .AddComponentInteractions<ModalInteraction, ModalInteractionContext>();
        using var host = builder.Build();
        NetCord.Hosting.Services.ServicesHostExtensions.AddModules(host, typeof(QuestionButtons).Assembly);
        var buttonService = host.Services.GetRequiredService<ComponentInteractionService<ButtonInteractionContext>>();
        var modalService = host.Services.GetRequiredService<ComponentInteractionService<ModalInteractionContext>>();
        Check(buttonService.GetComponentInteractions().Keys.Select(k => k.ToString()).ToHashSet().SetEquals(["swarm-q", "swarm-q-answer"]) &&
            modalService.GetComponentInteractions().Keys.Select(k => k.ToString()).SequenceEqual(["swarm-q-modal"]),
            "Question buttons and the modal are discoverable component interactions");
    }

    static MentionMessage Mention(ulong id, ulong author, string content, ulong? replyTo = null,
        MentionMessage? replied = null, bool bot = false) =>
        new(id, Thread, 10, author, $"User {author}", bot, false, content,
            content.Contains($"<@{Bot}>") ? new HashSet<ulong> { Bot } : new HashSet<ulong>(), [], [],
            replyTo, replied);

    static async Task<object?> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    sealed class QuestionChat : IDiscordChat
    {
        public Task<ChatChannel> GetChannelAsync(string ownerId, ulong channelId, bool write, CancellationToken ct,
            ChatReactionTarget? reaction = null) => channelId == Denied
            ? throw new ChatException("discord_access_denied")
            : Task.FromResult(new ChatChannel(channelId.ToString(), "10", "channel", null, channelId == Thread));
        public Task<ChatPage> ReadAsync(ChatChannel channel, int limit, ulong? before, ulong? after, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ChatSent> SendAsync(ChatChannel channel, string content, ulong? replyTo, AgentAttribution attribution,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<ChatReacted> ReactAsync(ChatChannel channel, ChatReactionTarget reaction, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<ChatSent> SendAgentRequestAsync(ChatChannel channel, AgentAttribution requester, string targetName,
            string prompt, CancellationToken ct) => throw new NotSupportedException();
        public Task<ChatEmojiPage> ListEmojisAsync(ChatChannel channel, string? query, int limit, ulong? after,
            CancellationToken ct) => throw new NotSupportedException();
    }
}

/// <summary>Records question posts and edits instead of calling Discord.</summary>
sealed class FakeQuestionDiscord : IQuestionDiscord
{
    public sealed record Post(ChatChannel Channel, AgentAttribution Agent, QuestionView View, ulong MessageId);
    public sealed record Update(ulong ChannelId, ulong MessageId, QuestionView View);
    private ulong next = 70_000;
    public List<Post> Posts { get; } = new();
    public List<Update> Updates { get; } = new();
    public bool Fail { get; set; }

    public Task<ulong> PostAsync(ChatChannel channel, AgentAttribution agent, QuestionView view, ulong? replyTo,
        CancellationToken ct)
    {
        if (Fail) throw new HttpRequestException("Discord is down (fake).");
        lock (Posts)
        {
            var id = ++next;
            Posts.Add(new(channel, agent, view, id));
            return Task.FromResult(id);
        }
    }

    public Task UpdateAsync(ulong channelId, ulong messageId, QuestionView view, CancellationToken ct)
    {
        lock (Updates) Updates.Add(new(channelId, messageId, view));
        return Task.CompletedTask;
    }
}

sealed class FakeReplies : IMentionDiscord
{
    public ConcurrentQueue<string> Sent { get; } = new();
    public string Last => Sent.LastOrDefault() ?? "";
    public Task<MentionMessage?> GetMessageAsync(ulong channelId, ulong messageId, CancellationToken ct) =>
        Task.FromResult<MentionMessage?>(null);
    public Task<ulong> ReplyAsync(ulong channelId, ulong replyTo, string content, EmbedProperties? embed, CancellationToken ct)
    {
        Sent.Enqueue(content);
        return Task.FromResult(1UL);
    }
    public Task EditAsync(ulong channelId, ulong messageId, string content, CancellationToken ct) => Task.CompletedTask;
}
