using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using DiscordBot.Commands;
using NetCord;
using NetCord.Rest;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;

/// <summary>@swarm mentions: routing, reply-to-agent, quoted context, quiet failures, and /workers.</summary>
static class SwarmMentionChecks
{
    const ulong Bot = 1000, Owner = 1, Member = 2, Outsider = 3;
    const ulong Thread = 222, Channel = 333, Listed = 555;

    public static async Task RunAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        await new ProjectProvisioning(database).ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "10",
                ["Workspace:Projects:0:MemberDiscordIds:0"] = Owner.ToString(),
                ["Workspace:Projects:0:MemberDiscordIds:1"] = Member.ToString()
            }).Build());

        var registry = new SessionRegistry(new SessionRepository(database));
        var defaults = new WorkerDefaults(new WorkerDefaultRepository(database), registry);
        var router = new AgentRouter(registry, new TestAgentSink(), new WorkRequestRepository(database));
        var submitted = new ConcurrentQueue<JsonElement>();
        var connection = Guid.NewGuid();
        router.Connect(connection, async (message, _) =>
        {
            var payload = JsonSerializer.SerializeToElement(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .GetProperty("payload");
            submitted.Enqueue(payload.Clone());
            await router.AcceptAsync(connection, "agent.reply", JsonSerializer.SerializeToElement(new
            {
                requestId = payload.GetProperty("requestId").GetGuid(),
                sessionId = payload.GetProperty("sessionId").GetGuid(), status = "queued"
            }));
        }, () => true);
        var discord = new FakeMentionDiscord();
        var mentions = new SwarmMentionService(registry, defaults, new AgentPromptDelivery(router), discord);

        var owner = new InstallationIdentity(Owner.ToString(), "owner-machine", "Owner laptop");
        var member = new InstallationIdentity(Member.ToString(), "member-machine", "Member desktop");
        var ownerT3 = new SessionRegistration(Guid.NewGuid(), "Owner-t3", "alpha", "t3", "solo", true, "claude-haiku");
        var ownerCodex = ownerT3 with { SessionId = Guid.NewGuid(), Name = "Owner-codex", Harness = "codex", Mode = "swarm", Model = "gpt-5" };
        var ownerOffline = ownerT3 with { SessionId = Guid.NewGuid(), Name = "Owner-offline" };
        var memberSwarm = ownerT3 with { SessionId = Guid.NewGuid(), Name = "Member-swarm", Mode = "swarm", Harness = "claude" };
        var memberSolo = ownerT3 with { SessionId = Guid.NewGuid(), Name = "Member-solo" };
        var memberOffline = memberSwarm with { SessionId = Guid.NewGuid(), Name = "Member-offline" };
        foreach (var registration in new[] { ownerT3, ownerCodex, ownerOffline })
            await registry.RegisterAsync(connection, owner, registration);
        foreach (var registration in new[] { memberSwarm, memberSolo, memberOffline })
            await registry.RegisterAsync(connection, member, registration);
        await registry.RemoveOwnedAsync(Owner.ToString(), ownerOffline.SessionId);
        await registry.RemoveOwnedAsync(Member.ToString(), memberOffline.SessionId);

        ulong nextId = 5000;
        MentionMessage Message(string content, ulong author = Owner, ulong channel = Thread, bool mentionsBot = true,
            MentionMessage? replyTo = null, ulong? replyToId = null, IReadOnlyList<MentionAttachment>? attachments = null,
            bool bot = false, bool webhook = false, ulong? guild = 10, IReadOnlyList<MentionEmbed>? embeds = null,
            string? name = null) =>
            new(++nextId, channel, guild, author, name ?? $"User {author}", bot, webhook, content,
                mentionsBot ? new HashSet<ulong> { Bot } : new HashSet<ulong>(), attachments ?? [], embeds ?? [],
                replyTo?.Id ?? replyToId, replyTo, new Dictionary<ulong, string> { [Bot] = "Swarm" });
        MentionMessage AgentPost(Guid session, string content, ulong channel = Thread) =>
            Message(content, Bot, channel, mentionsBot: false, bot: true, name: "Swarm",
                embeds: [new(null, null, $"Agent: x · Owner: y (1)\nHarness: codex · Project: alpha\nSession: {session} · Thread: #t ({channel})")]);
        async Task<(MentionOutcome Outcome, JsonElement? Sent, FakeMentionDiscord.Reply? Reply)> Mention(MentionMessage message)
        {
            submitted.Clear();
            discord.Replies.Clear();
            discord.Edits.Clear();
            var outcome = await mentions.HandleAsync(message, Bot);
            return (outcome, submitted.TryDequeue(out var payload) ? payload : null,
                discord.Replies.TryPeek(out var reply) ? reply : null);
        }

        // Ignored: bots, webhooks, the bot itself, DMs, @everyone/@here, and a reply's implicit ping of the bot.
        foreach (var (message, why) in new[]
        {
            (Message($"<@{Bot}> hi", bot: true), "another bot"),
            (Message($"<@{Bot}> hi", webhook: true), "a webhook"),
            (Message($"<@{Bot}> hi", author: Bot), "the bot itself"),
            (Message($"<@{Bot}> hi", guild: null), "a DM"),
            (Message("@everyone hi", mentionsBot: false), "@everyone"),
            (Message("@here hi", mentionsBot: false), "@here"),
            (Message("thanks!", replyTo: AgentPost(ownerT3.SessionId, "done")), "a reply that only pings the bot")
        })
        {
            var result = await Mention(message);
            Check(result is (MentionOutcome.Ignored, null, null), $"Mention from {why} is ignored silently");
        }

        // Empty prompt: quiet help.
        var help = await Mention(Message($"<@{Bot}>   "));
        Check(help.Outcome == MentionOutcome.Help && help.Sent is null && help.Reply!.Content.Contains("/setup-worker") &&
            help.Reply.Embed is null, "A bare mention gets the short help reply");

        // No default: fails loudly, nothing sent.
        var none = await Mention(Message($"<@{Bot}> ayo claude what are you doing?"));
        Check(none.Outcome == MentionOutcome.Refused && none.Sent is null && none.Reply!.Content.Contains("/setup-worker"),
            "Without a default the mention explains /setup-worker and sends nothing");

        // Thread default first.
        await defaults.SetAsync(Owner.ToString(), Thread, WorkerScope.Here, ownerT3.SessionId);
        await defaults.SetAsync(Owner.ToString(), Thread, WorkerScope.Everywhere, ownerCodex.SessionId);
        var inThread = Message($"<@!{Bot}> ayo claude what are you doing?");
        var routed = await Mention(inThread);
        Check(routed.Outcome == MentionOutcome.Sent && routed.Sent is { } payload &&
            payload.GetProperty("sessionId").GetGuid() == ownerT3.SessionId &&
            payload.GetProperty("prompt").GetString() == "ayo claude what are you doing?" &&
            payload.GetProperty("senderId").GetString() == Owner.ToString() &&
            payload.GetProperty("channelId").GetString() == Thread.ToString(),
            "A mention in a thread goes to the thread default, with the mention stripped");
        Check(routed.Reply is { ChannelId: Thread } receipt && receipt.ReplyTo == inThread.Id &&
            receipt.Embed?.Title == "Request to Owner-t3" && receipt.Embed.Description == "ayo claude what are you doing?" &&
            receipt.Embed.Footer?.Text == $"Session: {ownerT3.SessionId}" &&
            routed.Sent!.Value.GetProperty("promptMessageId").GetString() == receipt.Id.ToString(),
            "The receipt replies to the mention, names the session, and is the message the result replies to");
        Check(discord.Edits.Single() is var edit && edit.MessageId == routed.Reply!.Id && edit.Content.StartsWith("Queued"),
            "The receipt is updated with the delivery status");

        // Personal default where the channel has none.
        var personal = await Mention(Message($"<@{Bot}> status?", channel: Channel));
        Check(personal is { Outcome: MentionOutcome.Sent, Sent: { } p } &&
            p.GetProperty("sessionId").GetGuid() == ownerCodex.SessionId, "Elsewhere the personal default is used");

        // Offline default: fails loudly, never falls back to the online personal default.
        await defaults.SetAsync(Owner.ToString(), Thread, WorkerScope.Here, ownerOffline.SessionId);
        var offline = await Mention(Message($"<@{Bot}> hello"));
        Check(offline.Outcome == MentionOutcome.Refused && offline.Sent is null && discord.Replies.Count == 1 &&
            offline.Reply!.Content.Contains("Owner-offline") && offline.Reply.Content.Contains("offline") &&
            offline.Reply.Embed is null, "An offline default is reported quietly and nothing is sent");
        await defaults.SetAsync(Owner.ToString(), Thread, WorkerScope.Here, ownerT3.SessionId);

        // Reply to an agent's message: that agent, not the default, with the message as context.
        var agentPost = AgentPost(memberSwarm.SessionId, "I refactored the parser.");
        var toAgent = await Mention(Message($"<@{Bot}> did the tests pass?", replyTo: agentPost));
        Check(toAgent is { Outcome: MentionOutcome.Sent, Sent: { } a } &&
            a.GetProperty("sessionId").GetGuid() == memberSwarm.SessionId,
            "A reply to an agent post goes to that (Swarm, same project) agent instead of the default");
        var agentPrompt = toAgent.Sent!.Value.GetProperty("prompt").GetString()!;
        Check(agentPrompt.StartsWith("did the tests pass?") && agentPrompt.Contains("agent Member-swarm") &&
            agentPrompt.Contains("> I refactored the parser."), "The agent's message is quoted as context");
        Check(toAgent.Reply!.Embed!.Description!.StartsWith("did the tests pass?") &&
            !toAgent.Reply.Embed.Description.Contains("refactored"), "The receipt shows the person's text, not the quote");

        // Reply to a receipt (bot-authored, Session footer) reaches the same agent.
        var receiptPost = Message("Queued on the local connector.", Bot, mentionsBot: false, bot: true, name: "Swarm",
            embeds: [new("Request to Owner-codex", "earlier prompt", $"Session: {ownerCodex.SessionId}")]);
        var toReceipt = await Mention(Message($"<@{Bot}> and then?", replyTo: receiptPost));
        Check(toReceipt.Sent?.GetProperty("sessionId").GetGuid() == ownerCodex.SessionId &&
            toReceipt.Sent.Value.GetProperty("prompt").GetString()!.Contains("> Request to Owner-codex\n> earlier prompt"),
            "A reply to a receipt goes to its session and quotes the embed text");

        // Reply to an agent the caller can't prompt: fails loudly, no fallback.
        var forbidden = await Mention(Message($"<@{Bot}> do it", replyTo: AgentPost(memberSolo.SessionId, "solo")));
        Check(forbidden.Outcome == MentionOutcome.Refused && forbidden.Sent is null &&
            forbidden.Reply!.Content.Contains("can't prompt the agent you replied to"),
            "A reply to someone else's Solo agent is refused, not sent to the default");
        var outsider = await Mention(Message($"<@{Bot}> do it", Outsider, replyTo: agentPost));
        Check(outsider.Outcome == MentionOutcome.Refused && outsider.Sent is null,
            "A non-member replying to a Swarm agent is refused");
        var gone = await Mention(Message($"<@{Bot}> still there?", replyTo: AgentPost(ownerOffline.SessionId, "bye")));
        Check(gone.Outcome == MentionOutcome.Refused && gone.Sent is null && gone.Reply!.Content.Contains("offline"),
            "A reply to an offline agent is refused, not sent to the default");

        // A Session footer on a message the bot didn't write is ignored: the default gets it.
        var forged = Message("fake", Member, mentionsBot: false, name: "Mallory",
            embeds: [new(null, null, $"Session: {memberSwarm.SessionId}")]);
        var notForged = await Mention(Message($"<@{Bot}> hi", replyTo: forged));
        Check(notForged.Sent?.GetProperty("sessionId").GetGuid() == ownerT3.SessionId,
            "A footer on a human (or webhook) message never selects the session");

        // A reply whose message the gateway didn't include is fetched.
        discord.Stored[777] = Message("Let's ship the login page", Member, mentionsBot: false, name: "Ana") with { Id = 777 };
        var fetched = await Mention(Message($"<@{Bot}> agree?", replyToId: 777));
        Check(fetched.Sent?.GetProperty("prompt").GetString() is { } fetchedPrompt &&
            fetchedPrompt.Contains("from Ana") && fetchedPrompt.Contains("> Let's ship the login page"),
            "A replied-to message missing from the gateway payload is fetched for context");

        // Human context with attachments, and attachments on the person's own message.
        var withFiles = Message("see screenshot\nline two", Member, mentionsBot: false, name: "Ana",
            attachments: [new("bug.png", "https://cdn.discordapp.com/attachments/1/2/bug.png")]);
        var files = await Mention(Message($"<@{Bot}> fix <@{Member}>'s bug", replyTo: withFiles,
            attachments: [new("log.txt", "https://cdn.discordapp.com/attachments/1/3/log.txt")]) with
            { UserNames = new Dictionary<ulong, string> { [Bot] = "Swarm", [Member] = "Ana" } });
        var filesPrompt = files.Sent!.Value.GetProperty("prompt").GetString()!;
        Check(filesPrompt.StartsWith("fix @Ana's bug\n\nAttachments:\n- log.txt: https://cdn.discordapp.com/attachments/1/3/log.txt") &&
            filesPrompt.Contains("from Ana:\n> see screenshot\n> line two") &&
            filesPrompt.Contains("[attachment] bug.png: https://cdn.discordapp.com/attachments/1/2/bug.png"),
            "Own and replied attachments are included as links, and user mentions become names");

        // Truncation: the quote is shortened first; the person's own text is never cut.
        var own = new string('o', 3000);
        var longQuote = Message(new string('q', 5000), Member, mentionsBot: false, name: "Ana",
            attachments: [new("a.png", "https://cdn.discordapp.com/a.png")]);
        var truncated = await Mention(Message($"<@{Bot}> {own}", replyTo: longQuote));
        var truncatedPrompt = truncated.Sent!.Value.GetProperty("prompt").GetString()!;
        Check(truncatedPrompt.Length <= SwarmMentionService.MaxPrompt && truncatedPrompt.StartsWith(own + "\n\n---") &&
            truncatedPrompt.Contains("q…") && truncatedPrompt.EndsWith("a.png"),
            "A long quote is cut with an ellipsis to fit 4000 characters, keeping the person's text whole");
        var crowded = SwarmMentionService.BuildPrompt(new string('o', 3900),
            new("Ana", "hello there", [new("a.png", "https://cdn.discordapp.com/" + new string('x', 200))]));
        Check(crowded.Length <= 4000 && crowded.Contains("> hello there") && !crowded.Contains("a.png"),
            "Attachment links of the quote go before its text does");
        Check(SwarmMentionService.BuildPrompt(new string('o', 3990), new("Ana", "hello", [])) == new string('o', 3990),
            "With no room the context is dropped and the person's text is sent alone");
        foreach (var size in new[] { 3500, 3800, 3900, 3950 })
        {
            var built = SwarmMentionService.BuildPrompt(new string('o', size), new("Ana", "line\n" + new string('é', 900) + "\n🌍🌍", []));
            Check(built.Length <= 4000 && built.StartsWith(new string('o', size)) && !char.IsHighSurrogate(built[^1]),
                $"Truncation stays within the limit and on character boundaries ({size})");
        }
        var tooLong = await Mention(Message($"<@{Bot}> " + new string('o', 4001)));
        Check(tooLong.Outcome == MentionOutcome.Refused && tooLong.Sent is null && tooLong.Reply!.Content.Contains("4000"),
            "A prompt over the limit is refused rather than cut");

        CheckFooterParsing(memberSwarm.SessionId);

        // /workers: who has which default here, only for sessions the viewer could prompt.
        await defaults.SetAsync(Member.ToString(), Listed, WorkerScope.Here, memberSwarm.SessionId);
        await defaults.SetAsync(Owner.ToString(), Listed, WorkerScope.Here, ownerT3.SessionId);
        await defaults.SetAsync(Outsider.ToString(), Listed, WorkerScope.Here, memberSolo.SessionId);
        await defaults.SetAsync(Outsider.ToString(), Listed, WorkerScope.Everywhere, memberOffline.SessionId);
        var ownerView = await defaults.ListAsync(Owner.ToString(), Listed);
        Check(ownerView.Count(x => x.Scope == WorkerScope.Here) == 3, "Every default here is considered");
        Check(ownerView.Single(x => x.UserId == Owner.ToString() && x.Scope == WorkerScope.Here) is
            { Visible: true, SessionName: "Owner-t3", Model: "claude-haiku", MachineName: "Owner laptop", Harness: "t3", Online: true },
            "The viewer's own default shows session, model, machine and online state");
        Check(ownerView.Single(x => x.UserId == Member.ToString()) is { Visible: true, SessionName: "Member-swarm" },
            "A Swarm session in the viewer's project is visible");
        Check(ownerView.Single(x => x.UserId == Outsider.ToString()) is { Visible: false, SessionName: null, MachineName: null },
            "A default pointing at a Solo session of someone else carries no details");
        Check(ownerView.Single(x => x.Scope == WorkerScope.Everywhere) is { SessionName: "Owner-codex", Online: true },
            "The viewer's personal default is listed separately");
        var ownerText = WorkersCommand.Format(ownerView);
        Check(ownerText.Contains($"<@{Member}> → `Member-swarm` (claude · claude-haiku · on Member desktop) — 🟢 online") &&
            ownerText.Contains($"<@{Owner}> → `Owner-t3`") && !ownerText.Contains("Member-solo") &&
            !ownerText.Contains($"<@{Outsider}>") &&
            ownerText.Contains("**Your personal default (everywhere):** `Owner-codex` (codex · gpt-5 · on Owner laptop) — 🟢 online"),
            "/workers lists visible defaults and the caller's personal default, and omits hidden ones entirely");
        var outsiderView = await defaults.ListAsync(Outsider.ToString(), Listed);
        Check(outsiderView.Where(x => x.Visible).Select(x => x.UserId).Distinct().SequenceEqual([Outsider.ToString()]),
            "A non-member sees only their own defaults");
        Check(outsiderView.Single(x => x.Scope == WorkerScope.Everywhere) is { Visible: true, SessionName: "Member-offline", Online: false },
            "The caller's own personal default is shown even if offline");
        var outsiderText = WorkersCommand.Format(outsiderView);
        Check(!outsiderText.Contains("Owner-t3") && !outsiderText.Contains("Member-swarm") &&
            outsiderText.Contains("— ⚫ offline"), "Hidden sessions never appear in /workers text");
        await defaults.SetAsync(Member.ToString(), Listed, WorkerScope.Here, memberOffline.SessionId);
        Check((await defaults.ListAsync(Owner.ToString(), Listed)).Single(x => x.UserId == Member.ToString()) is
            { Visible: true, SessionName: "Member-offline", Online: false, MachineName: "Member desktop" },
            "An offline Swarm session the viewer could prompt is shown as offline using stored details");
        Check((await defaults.ListAsync("nobody", 999)) is [], "No defaults, no rows");
        Check(WorkersCommand.Format([]).Contains("Nobody you can see has one here") && WorkersCommand.Format([]).Contains("not set"),
            "An empty /workers explains how to set one");

        await CheckDiscordClientAsync();
        Console.WriteLine("@swarm mention and /workers checks passed.");
    }

    static void CheckFooterParsing(Guid session)
    {
        Check(AgentMessagePresentation.SessionFromFooter($"Agent: a · Owner: b (1)\nSession: {session} · Thread: #x (2)") == session,
            "The attribution footer's session is parsed");
        Check(AgentMessagePresentation.SessionFromFooter($"Agent: Session: {session}") is null &&
            AgentMessagePresentation.SessionFromFooter("Session: not-a-guid") is null &&
            AgentMessagePresentation.SessionFromFooter(null) is null, "Only a line-leading Session: <guid> counts");
    }

    /// <summary>The REST adapter posts quiet replies and reads gateway messages faithfully.</summary>
    static async Task CheckDiscordClientAsync()
    {
        using var handler = new RestHandler();
        using var requests = new RestRequestHandler(handler);
        var rest = new RestClient(new RestClientConfiguration { RequestHandler = requests });
        var client = new DiscordMentionClient(rest);
        var id = await client.ReplyAsync(456, 77, "Not sent: offline", null, default);
        using (var posted = JsonDocument.Parse(handler.Bodies.Dequeue()))
        {
            var root = posted.RootElement;
            Check(id == 900 && (root.GetProperty("flags").GetInt32() & (int)MessageFlags.SuppressNotifications) != 0 &&
                root.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength() == 0 &&
                // Discord's default for a missing replied_user is false.
                !(root.GetProperty("allowed_mentions").TryGetProperty("replied_user", out var replied) && replied.GetBoolean()) &&
                root.GetProperty("message_reference").GetProperty("message_id").ToString() == "77",
                "Mention replies are silent, mention nobody (not even the replied user) and reply to the message");
        }
        await client.EditAsync(456, 900, "Queued", default);
        using (var edited = JsonDocument.Parse(handler.Bodies.Dequeue()))
            Check(edited.RootElement.GetProperty("content").GetString() == "Queued" && handler.LastMethod == HttpMethod.Patch,
                "The receipt is edited in place");
        Check(await client.GetMessageAsync(456, 404, default) is null, "A deleted replied-to message yields no context");

        var fetched = (await client.GetMessageAsync(456, 5, default))!;
        Check(fetched is { Id: 5, AuthorId: 1000, AuthorIsBot: true, AuthorName: "Swarm", ReplyToMessageId: 4 } &&
            fetched.Embeds.Single().Footer == "Session: 3f2504e0-4f89-11d3-9a0c-0305e82c3301" &&
            fetched.Attachments.Single().Url == "https://cdn.discordapp.com/attachments/456/11/clip.png" &&
            fetched.MentionedUserIds.Contains(42UL) && fetched.UserNames![42] == "Ana",
            "REST messages map author, reply, footer, attachments and mentioned names");
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    sealed class FakeMentionDiscord : IMentionDiscord
    {
        public sealed record Reply(ulong Id, ulong ChannelId, ulong ReplyTo, string Content, EmbedProperties? Embed);
        public ConcurrentQueue<Reply> Replies { get; } = new();
        public ConcurrentQueue<(ulong ChannelId, ulong MessageId, string Content)> Edits { get; } = new();
        public Dictionary<ulong, MentionMessage> Stored { get; } = new();
        private ulong _next = 9000;

        public Task<MentionMessage?> GetMessageAsync(ulong channelId, ulong messageId, CancellationToken ct) =>
            Task.FromResult(Stored.GetValueOrDefault(messageId));

        public Task<ulong> ReplyAsync(ulong channelId, ulong replyTo, string content, EmbedProperties? embed, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref _next);
            Replies.Enqueue(new(id, channelId, replyTo, content, embed));
            return Task.FromResult(id);
        }

        public Task EditAsync(ulong channelId, ulong messageId, string content, CancellationToken ct)
        {
            Edits.Enqueue((channelId, messageId, content));
            return Task.CompletedTask;
        }
    }

    sealed class RestHandler : HttpMessageHandler
    {
        public Queue<string> Bodies { get; } = new();
        public HttpMethod? LastMethod;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastMethod = request.Method;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Content is not null) Bodies.Enqueue(await request.Content.ReadAsStringAsync(ct));
            if (path.EndsWith("/messages/404"))
                return new(HttpStatusCode.NotFound) { Content = new StringContent(
                    "{\"code\":10008,\"message\":\"Unknown Message\"}", Encoding.UTF8, "application/json") };
            object body = new
            {
                id = path.EndsWith("/messages/5") ? "5" : "900", channel_id = "456", type = path.EndsWith("/messages/5") ? 19 : 0,
                content = "Agent result", timestamp = DateTimeOffset.UtcNow,
                author = new { id = "1000", username = "swarm", global_name = "Swarm", bot = true, discriminator = "0" },
                message_reference = new { message_id = "4", channel_id = "456" },
                attachments = new[] { new { id = "11", filename = "clip.png", size = 128,
                    url = "https://cdn.discordapp.com/attachments/456/11/clip.png",
                    proxy_url = "https://media.discordapp.net/attachments/456/11/clip.png" } },
                embeds = new[] { new { footer = new { text = "Session: 3f2504e0-4f89-11d3-9a0c-0305e82c3301" } } },
                mentions = new[] { new { id = "42", username = "ana", global_name = "Ana", discriminator = "0" } },
                mention_roles = Array.Empty<string>()
            };
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
        }
    }
}
