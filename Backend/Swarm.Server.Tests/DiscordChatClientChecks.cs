using System.Net;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using DiscordBot.Commands;
using NetCord;
using NetCord.Rest;
using Swarm.Server.Connections;

static class DiscordChatClientChecks
{
    public static async Task RunAsync()
    {
        using var handler = new DiscordHandler();
        using var requests = new RestRequestHandler(handler);
        var rest = new RestClient(new RestClientConfiguration { RequestHandler = requests });
        var client = new DiscordChatClient(rest);
        var thread = await client.GetChannelAsync("42", 456, true, default);
        Assert(thread.IsThread && thread.ParentId == "123", "Thread metadata must retain its parent");
        var agent = new AgentAttribution(Guid.NewGuid(), "Backend agent", "42", "codex", "swarm", "Laptop", "machine-1");
        await client.SendAsync(thread, "Reply @everyone", 5, agent, default);
        using var posted = JsonDocument.Parse(handler.Posted!);
        Assert(posted.RootElement.GetProperty("content").GetString() == "Reply @everyone",
            "Attribution must appear beneath the message instead of being prepended to its body");
        var footer = posted.RootElement.GetProperty("embeds")[0].GetProperty("footer").GetProperty("text").GetString()!;
        await client.SendAgentRequestAsync(thread, agent, "Helper", "Run the tests @everyone", default);
        using (var request = JsonDocument.Parse(handler.Posted!))
        {
            var embed = request.RootElement.GetProperty("embeds")[0];
            Assert(embed.GetProperty("title").GetString() == "Backend agent → Helper" &&
                embed.GetProperty("description").GetString() == "\u201cRun the tests @everyone\u201d" &&
                (request.RootElement.GetProperty("flags").GetInt32() & (int)MessageFlags.SuppressNotifications) != 0 &&
                request.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength() == 0,
                "An agent request is one silent embed: requester → target and the quoted prompt, without mentions");
        }
        Assert(footer.Contains("Agent: Backend agent") && footer.Contains("Owner: @owner (42)") &&
            footer.Contains("Harness: codex") && footer.Contains("Project: swarm") && footer.Contains("Machine: Laptop (machine-1)") &&
            footer.Contains(agent.SessionId.ToString()) && footer.Contains("Thread: #work (456)"),
            "The footer must identify the named agent, owner, harness, project, machine, session and exact thread");
        Assert(posted.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength() == 0,
            "Agent messages must disable mentions");
        Assert(posted.RootElement.GetProperty("message_reference").GetProperty("message_id").ToString() == "5",
            "Reply reference must reach Discord");
        Assert(posted.RootElement.GetProperty("message_reference").GetProperty("fail_if_not_exists").GetBoolean(),
            "Deleted reply targets must fail explicitly");
        var page = await client.ReadAsync(thread, 2, null, null, default);
        Assert(page.Messages.Select(m => m.Id).SequenceEqual(new[] { "4", "5" }) &&
            page.NextBeforeMessageId == "4" && page.NextAfterMessageId == "5",
            "Newest-first Discord history must become chronological with both cursors");
        Assert(page.Messages.All(m => m.Footer == "Agent: other agent"), "History must preserve footer attribution");
        Assert(page.Messages[0].ReplyToMessageId is null && page.Messages[1].ReplyToMessageId == "4",
            "History must retain reply targets");
        Assert(page.Messages[1].Attachments.Single() is { Name: "clip.png", ContentType: "image/png", Size: 128 },
            "History must preserve attachment type and size for image selection");
        var older = await client.ReadAsync(thread, 2, 4, null, default);
        Assert(older.Messages.Select(m => m.Id).SequenceEqual(new[] { "2", "3" }) && older.NextBeforeMessageId == "2",
            "The before cursor must exclude its anchor");
        var newer = await client.ReadAsync(thread, 2, null, 1, default);
        Assert(newer.Messages.Select(m => m.Id).SequenceEqual(new[] { "2", "3" }) &&
            newer.NextBeforeMessageId == "2" && newer.NextAfterMessageId == "3",
            "The after cursor must return the oldest unseen messages first");
        var caughtUp = await client.ReadAsync(thread, 2, null, ulong.Parse(newer.NextAfterMessageId!), default);
        Assert(caughtUp.Messages.Select(m => m.Id).SequenceEqual(new[] { "4", "5" }) && caughtUp.NextAfterMessageId == "5",
            "A limited forward page must allow fetching every remaining reply");
        var empty = await client.ReadAsync(thread, 2, null, 5, default);
        Assert(empty.Messages.Length == 0 && empty.NextBeforeMessageId is null && empty.NextAfterMessageId == "5",
            "An empty poll must preserve its after cursor");
        Assert(page.Messages[^1].Reactions is { } reactions && reactions.SequenceEqual(new ChatReaction[]
            { new("👍", 2, true), new("wave:123456789", 3, false) }),
            "History must expose Unicode and custom reaction counts and bot participation");
        await CheckReactionsAsync(client, handler);
        var catalog = await client.ListEmojisAsync(thread, "SHIP", 1, null, default);
        Assert(catalog.GuildId == "1" && catalog.NextAfterEmojiId == "10" &&
            catalog.Emojis.Single() == new ChatGuildEmoji("10", "shipit", false, false, "shipit:10", "<:shipit:10>"),
            "Guild emoji lookup returns matching static emoji and a cursor");
        var next = await client.ListEmojisAsync(thread, "ship", 1, 10, default);
        Assert(next.NextAfterEmojiId is null && next.Emojis.Single() ==
            new ChatGuildEmoji("20", "spaceship", true, true, "spaceship:20", "<a:spaceship:20>"),
            "Guild emoji lookup includes animated syntax and role restrictions, and skips unavailable emoji");
        var output = new string('a', 1799) + "🌍" + new string('b', 2000);
        var parts = AgentMessagePresentation.Split(output);
        Assert(string.Concat(parts) == output && parts.All(p => p.Length <= 1800 && !char.IsHighSurrogate(p[^1])),
            "Long automatic replies must preserve text and Unicode boundaries");
        var requestId = Guid.NewGuid();
        var prompt = new string('p', 3999) + "?";
        var receipt = AgentMessagePresentation.PromptReceipt("Backend agent", prompt);
        Assert(receipt.Description == prompt, "Public receipts must retain the complete 4000-character prompt");
        var unknown = AgentMessagePresentation.ResultText(new(requestId, agent.SessionId, "unknown",
            Error: "native_queue_check_local_codex"));
        Assert(unknown.Contains("could not confirm") && unknown.Contains("before resending") &&
            !unknown.Contains("native_queue_check_local_codex"), "Uncertain delivery must explain the problem in plain language");
        handler.PostedMessages.Clear();
        handler.ExpectedPosts = parts.Count;
        using (var publisher = new AgentDiscordPublisher(rest, NullLogger<AgentDiscordPublisher>.Instance))
        {
            await publisher.StartAsync(default);
            try
            {
                await publisher.PublishAsync(new("99", 456, agent, Prompt: prompt, PromptMessageId: 42),
                    new(requestId, agent.SessionId, "completed", output));
                await handler.PostsCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var published = new List<string>();
                int index = 0;
                foreach (var json in handler.PostedMessages)
                {
                    using var part = JsonDocument.Parse(json);
                    published.Add(part.RootElement.GetProperty("content").GetString()!);
                    var reference = part.RootElement.GetProperty("message_reference");
                    Assert(reference.GetProperty("message_id").ToString() == "42" &&
                        !reference.GetProperty("fail_if_not_exists").GetBoolean(),
                        "Automatic replies must reference the prompt receipt and tolerate its deletion");
                    var preview = part.RootElement.GetProperty("embeds")[0].GetProperty("fields")[0];
                    Assert(preview.GetProperty("name").GetString() == "In response to" &&
                        preview.GetProperty("value").GetString() is { Length: <= 800 } excerpt && excerpt.StartsWith("ppp"),
                        "Each reply must include a bounded excerpt of the actual originating prompt");
                    var partFooter = part.RootElement.GetProperty("embeds")[0].GetProperty("footer").GetProperty("text").GetString()!;
                    Assert(partFooter.Length <= 2048 && partFooter.Contains(requestId.ToString()) &&
                        partFooter.Contains($"Part {++index}/{parts.Count}") && partFooter.Contains(agent.SessionId.ToString()) &&
                        partFooter.Contains("Owner: @owner (42)") && partFooter.Contains("Thread: #work (456)"),
                        "Every published split reply must retain its owner, thread, session, request and part attribution");
                }
                Assert(string.Concat(published) == output, "Automatic publication must preserve the complete response body");
            }
            finally { await publisher.StopAsync(default); }
        }
        handler.LargeMessages = true;
        var bounded = await client.ReadAsync(thread, 50, null, null, default);
        Assert(bounded.Messages.Length == 2 && bounded.NextBeforeMessageId == "4" &&
            JsonSerializer.SerializeToUtf8Bytes(bounded).Length < 64 * 1024,
            "Escaped Unicode history must fit the wire frame and retain a cursor for excluded messages");
        var boundedForward = await client.ReadAsync(thread, 50, null, 1, default);
        Assert(boundedForward.Messages.Select(m => m.Id).SequenceEqual(new[] { "2", "3" }) &&
            boundedForward.NextAfterMessageId == "3" && JsonSerializer.SerializeToUtf8Bytes(boundedForward).Length < 64 * 1024,
            "Frame truncation must leave the after cursor at the last delivered message");
        handler.DenyView = true;
        await Denied(() => client.GetChannelAsync("42", 456, false, default));
        handler.DenyView = false;
        handler.DenyThreadSend = true;
        await Denied(() => client.GetChannelAsync("42", 456, true, default));
        handler.DenyThreadSend = false;
        handler.PrivateThread = true;
        await Denied(() => client.GetChannelAsync("42", 456, false, default));
        handler.PrivateThread = false;
        handler.Archived = true;
        await Denied(() => client.GetChannelAsync("42", 456, true, default));
        Console.WriteLine("Discord REST permission, thread, history, reply and reaction checks passed.");
    }

    private static async Task CheckReactionsAsync(DiscordChatClient client, DiscordHandler handler)
    {
        handler.DenyThreadSend = true; // Reacting doesn't require permission to send a message.
        foreach (var (input, normalized) in new[]
        {
            ("👍", "👍"), ("👩🏽‍💻", "👩🏽‍💻"), ("❤️", "❤️"), ("1️⃣", "1️⃣"), ("🇸🇮", "🇸🇮"),
            ("<:wave:123456789>", "wave:123456789"), ("<a:wave:123456789>", "wave:123456789"),
            ("wave:123456789", "wave:123456789")
        })
        {
            var target = ChatReactionTarget.Parse(5, input);
            var channel = await client.GetChannelAsync("42", 456, false, default, target);
            var result = await client.ReactAsync(channel, target, default);
            Assert(result == new ChatReacted("456", "5", normalized) &&
                handler.ReactionPath == $"/api/v10/channels/456/messages/5/reactions/{Uri.EscapeDataString(normalized)}/@me",
                $"The reaction PUT must encode {normalized} once and address the bot reaction: {handler.ReactionPath}");
        }
        handler.DenyThreadSend = false;
        foreach (var invalid in new[] { "", "text", "é", "👍👍", "👍/x", "<:wave:0>", "<a:wave:18446744073709551616>", "<wave:1>", "%F0%9F%91%8D" })
            await ChatError(() => Task.FromResult(ChatReactionTarget.Parse(5, invalid)), "invalid_emoji");

        var thumbsUp = ChatReactionTarget.Parse(5, "👍");
        var newEmoji = ChatReactionTarget.Parse(5, "😀");
        var custom = ChatReactionTarget.Parse(5, "<:wave:123456789>");
        var thread = await client.GetChannelAsync("42", 456, false, default, thumbsUp);
        foreach (var (status, code, target, expected) in new[]
        {
            (HttpStatusCode.NotFound, 10008, thumbsUp, "discord_message_not_found"),
            (HttpStatusCode.BadRequest, 10014, newEmoji, "invalid_emoji"),
            (HttpStatusCode.BadRequest, 10014, custom, "discord_custom_emoji_unknown_or_inaccessible"),
            (HttpStatusCode.Forbidden, 50013, thumbsUp, "discord_bot_missing_reaction_permissions"),
            (HttpStatusCode.BadRequest, 50083, thumbsUp, "discord_thread_archived_or_locked")
        })
        {
            handler.ReactionError = (status, code);
            await ChatError(() => client.ReactAsync(thread, target, default), expected);
        }
        handler.ReactionError = null;
        handler.DenyView = true;
        await ChatError(() => client.GetChannelAsync("42", 456, false, default, thumbsUp), "discord_access_denied");
        handler.DenyView = false;
        handler.DenyHistory = true;
        await ChatError(() => client.GetChannelAsync("42", 456, false, default, thumbsUp), "discord_owner_missing_read_message_history");
        handler.DenyHistory = false;
        handler.DenyAddReactions = true;
        await client.GetChannelAsync("42", 456, false, default, thumbsUp);
        await ChatError(() => client.GetChannelAsync("42", 456, false, default, newEmoji), "discord_owner_missing_add_reactions");
        handler.DenyAddReactions = false;
        handler.PrivateThread = true;
        await Denied(() => client.GetChannelAsync("42", 456, false, default, thumbsUp));
        handler.PrivateThread = false;
        handler.Archived = true;
        await ChatError(() => client.GetChannelAsync("42", 456, false, default, thumbsUp), "discord_thread_archived_or_locked");
        handler.Archived = false;
        handler.Locked = true;
        await ChatError(() => client.GetChannelAsync("42", 456, false, default, thumbsUp), "discord_thread_archived_or_locked");
        handler.Locked = false;
    }

    private static async Task ChatError(Func<Task> action, string expected)
    {
        try { await action(); }
        catch (ChatException error) when (error.Message == expected) { return; }
        throw new Exception($"Expected Discord chat error {expected}");
    }

    private static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static async Task Denied(Func<Task<ChatChannel>> action)
    {
        try { await action(); }
        catch (ChatException) { return; }
        catch (RestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) { return; }
        throw new Exception("Discord permission denial was not enforced");
    }

    private sealed class DiscordHandler : HttpMessageHandler
    {
        public bool DenyView, DenyHistory, DenyAddReactions, DenyThreadSend, PrivateThread, Archived, Locked, LargeMessages;
        public string? ReactionPath;
        public (HttpStatusCode Status, int Code)? ReactionError;
        public string? Posted;
        public ConcurrentQueue<string> PostedMessages { get; } = new();
        public int ExpectedPosts = int.MaxValue;
        public TaskCompletionSource PostsCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object body;
            if (request.Method == HttpMethod.Put && path.Contains("/reactions/"))
            {
                ReactionPath = path;
                if (ReactionError is { } error)
                    return new(error.Status) { Content = new StringContent(
                        JsonSerializer.Serialize(new { code = error.Code, message = "Discord reaction error" }),
                        Encoding.UTF8, "application/json") };
                return new(HttpStatusCode.NoContent);
            }
            if (path.EndsWith("/channels/456/messages") && request.Method == HttpMethod.Post)
            {
                Posted = await request.Content!.ReadAsStringAsync(ct);
                PostedMessages.Enqueue(Posted);
                if (PostedMessages.Count == ExpectedPosts) PostsCompleted.TrySetResult();
                body = Message("900");
            }
            else if (path.EndsWith("/channels/456/messages"))
            {
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                var ids = Enumerable.Range(1, 5);
                var limit = int.Parse(query["limit"]!);
                body = (query["after"] is { } after
                    ? ids.Where(id => id > int.Parse(after)).Take(limit).Reverse()
                    : ids.Reverse().Where(id => (ulong)id < ulong.Parse(query["before"] ?? "6")).Take(limit))
                    .Select(id => Message(id.ToString())).ToArray();
            }
            else if (path.EndsWith("/channels/456/messages/5")) body = Message("5");
            else if (path.EndsWith("/guilds/1/emojis")) body = new[] {
                new { id = "20", name = "spaceship", animated = true, available = true, roles = new[] { "42" } },
                new { id = "5", name = "unrelated", animated = false, available = true, roles = Array.Empty<string>() },
                new { id = "10", name = "shipit", animated = false, available = true, roles = Array.Empty<string>() },
                new { id = "30", name = "ship_disabled", animated = false, available = false, roles = Array.Empty<string>() }
            };
            else if (path.EndsWith("/channels/456/thread-members/42"))
                return new(HttpStatusCode.NotFound) { Content = new StringContent("{\"code\":10007,\"message\":\"Unknown Member\"}") };
            else if (path.EndsWith("/channels/123"))
                body = new { id = "123", guild_id = "1", type = 0, name = "general", permission_overwrites = new[] {
                    new { id = "42", type = 1, allow = "0", deny = DenyView ? ((ulong)Permissions.ViewChannel).ToString() : "0" } } };
            else if (path.EndsWith("/channels/456"))
                body = new { id = "456", guild_id = "1", parent_id = "123", type = PrivateThread ? 12 : 11, name = "work",
                    thread_metadata = new { archived = Archived, locked = Locked, auto_archive_duration = 60,
                        archive_timestamp = DateTimeOffset.UtcNow } };
            else if (path.EndsWith("/guilds/1/members/42"))
                body = new { user = new { id = "42", username = "owner", discriminator = "0" }, roles = Array.Empty<string>() };
            else if (path.EndsWith("/users/42")) body = new { id = "42", username = "owner", discriminator = "0" };
            else if (path.EndsWith("/guilds/1"))
                body = new { id = "1", owner_id = "99", name = "Guild", roles = new[] { new { id = "1", name = "@everyone",
                    permissions = ((ulong)(Permissions.ViewChannel | Permissions.SendMessages |
                        (DenyHistory ? 0 : Permissions.ReadMessageHistory) | (DenyAddReactions ? 0 : Permissions.AddReactions) |
                        (DenyThreadSend ? 0 : Permissions.SendMessagesInThreads))).ToString() } },
                    emojis = Array.Empty<object>(), features = Array.Empty<string>(), stickers = Array.Empty<object>() };
            else throw new Exception("Unexpected Discord REST route: " + path);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body),
                System.Text.Encoding.UTF8, "application/json") };
        }

        private object Message(string id) => new { id, channel_id = "456",
            content = LargeMessages ? string.Concat(Enumerable.Repeat("🌍", 2000)) : "Message " + id,
            author = new { id = "42", username = "owner", discriminator = "0" }, timestamp = DateTimeOffset.UtcNow,
            message_reference = id == "5" ? new { message_id = "4" } : null,
            attachments = id == "5" ? new[] { new { id = "11", filename = "clip.png", size = 128, content_type = "image/png",
                url = "https://cdn.discordapp.com/attachments/456/11/clip.png",
                proxy_url = "https://media.discordapp.net/attachments/456/11/clip.png" } } : [],
            embeds = new[] { new { footer = new { text = "Agent: other agent" } } }, mentions = Array.Empty<object>(),
            mention_roles = Array.Empty<string>(),
            reactions = id == "5" ? new object[] {
                new { count = 2, me = true, emoji = new { name = "👍" } },
                new { count = 3, me = false, emoji = new { id = "123456789", name = "wave" } }
            } : Array.Empty<object>() };
    }
}
