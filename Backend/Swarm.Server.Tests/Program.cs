using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Workspace;
using Swarm.Server.Classi;
using System.Threading.RateLimiting;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.RateLimiting;
using Swarm.Server.Connections;
using Swarm.Server.Controllers;
using Swarm.Server.Diagnostics;
using DiscordBot.Commands;
using NetCord.Services.ApplicationCommands;
using NetCord;

if (args.Contains("--serve"))
{
    // A separate loopback-only test host: never included in the production application.
    var builder = WebApplication.CreateBuilder(args.Where(arg => arg != "--serve").ToArray());
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls(builder.Configuration["test-url"] ?? "http://127.0.0.1:0");
    using var hostDatabase = new TestDatabase();
    await new CreateDatabase(hostDatabase.Database).InitializeAsync();
    var workspaceConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Workspace:Projects:0:Key"] = "swarm", ["Workspace:Projects:0:GuildId"] = "1",
        ["Workspace:Projects:0:JiraProjectKey"] = FakeJira.Project,
        ["Workspace:Projects:0:DiscordCategoryId"] = FakeIssueDiscord.Category.ToString(),
        ["Workspace:Projects:0:MemberDiscordIds:0"] = "discord-test-owner",
        // Connector tests prompt the owner's Swarm sessions as fellow project members.
        ["Workspace:Projects:0:MemberDiscordIds:1"] = "other-user",
        ["Workspace:Projects:0:MemberDiscordIds:2"] = "another-user",
        // A second server: "outsider" may prompt the owner's "other" sessions but not "swarm" ones.
        ["Workspace:Projects:1:Key"] = "other", ["Workspace:Projects:1:GuildId"] = "2",
        ["Workspace:Projects:1:MemberDiscordIds:0"] = "discord-test-owner",
        ["Workspace:Projects:1:MemberDiscordIds:1"] = "outsider"
    }).Build();
    await new ProjectProvisioning(hostDatabase.Database).ApplyAsync(workspaceConfiguration);
    builder.Services.AddSingleton(hostDatabase.Database);
    builder.Services.AddSingleton<CredentialRepository>();
    builder.Services.AddSingleton<SessionRepository>();
    builder.Services.AddSingleton<WorkRequestRepository>();
    builder.Services.AddSingleton<IWorkspaceRepository, WorkspaceRepository>();
    // Initiatives and work items go to an in-memory fake Jira, and their threads to a fake Discord.
    var fakeJira = new FakeJira();
    var fakeJiraClient = fakeJira.Client();
    var issueThreads = new Swarm.Server.Issues.IssueThreadService(hostDatabase.Database, fakeJiraClient,
        new FakeIssueDiscord(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Swarm.Server.Issues.IssueThreadService>.Instance);
    builder.Services.AddSingleton<IIssueTracker>(new Swarm.Server.Jira.JiraTracker(hostDatabase.Database, fakeJiraClient, issueThreads));
    builder.Services.AddSingleton<WorkspaceService>();
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<PairingService>();
    builder.Services.AddSingleton<SessionRegistry>();
    builder.Services.AddSingleton<TestAgentSink>();
    builder.Services.AddSingleton<IAgentEventSink>(s => s.GetRequiredService<TestAgentSink>());
    builder.Services.AddSingleton<AgentRouter>();
    builder.Services.AddSingleton<WorkerDefaultRepository>();
    builder.Services.AddSingleton<WorkerDefaults>();
    builder.Services.AddSingleton<AgentSpawner>();
    builder.Services.AddSingleton<AgentDelegation>();
    // Host projects have no Discord category, so no #agents channel is ever created here.
    builder.Services.AddSingleton(new Swarm.Server.Issues.ProjectAgentChannel(hostDatabase.Database,
        new FakeIssueDiscord(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Swarm.Server.Issues.ProjectAgentChannel>.Instance));
    builder.Services.AddSingleton(AgentDelegationOptions.From(builder.Configuration));
    builder.Services.AddSingleton<TestDiscordChat>();
    builder.Services.AddSingleton<IDiscordChat>(s => s.GetRequiredService<TestDiscordChat>());
    builder.Services.AddSingleton<DiscordChatService>();
    // Questions post to a recording fake; answers arrive through /test/question/... below.
    builder.Services.AddSingleton<QuestionRepository>();
    builder.Services.AddSingleton(new Swarm.Server.Questions.QuestionOptions(TimeSpan.FromHours(24),
        ReconnectDelay: TimeSpan.Zero));
    builder.Services.AddSingleton<FakeQuestionDiscord>();
    builder.Services.AddSingleton<Swarm.Server.Questions.IQuestionDiscord>(s => s.GetRequiredService<FakeQuestionDiscord>());
    builder.Services.AddSingleton<IMentionDiscord, FakeReplies>();
    builder.Services.AddSingleton<Swarm.Server.Questions.QuestionService>();
    builder.Services.AddSingleton(s => new RecordingOverlapPublisher(s.GetRequiredService<AgentRouter>()));
    builder.Services.AddSingleton<IOverlapPublisher>(s => s.GetRequiredService<RecordingOverlapPublisher>());
    builder.Services.AddSingleton<OverlapTracker>();
    builder.Services.AddSingleton<ConnectionDiagnostics>();
    builder.Services.AddControllers().AddApplicationPart(typeof(PairingController).Assembly);
    builder.Services.AddRateLimiter(o => o.AddFixedWindowLimiter("pairing", limiter =>
    {
        limiter.PermitLimit = 1000;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
    }));
    var app = builder.Build();
    app.UseWebSockets(new() { KeepAliveInterval = TimeSpan.FromSeconds(5) });
    app.UseRateLimiter();
    var sockets = new System.Collections.Concurrent.ConcurrentDictionary<string, HttpContext>();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path != "/ws/sessions") { await next(context); return; }
        sockets[context.TraceIdentifier] = context;
        try { await next(context); }
        finally { sockets.TryRemove(context.TraceIdentifier, out _); }
    });
    app.MapControllers();
    app.MapPost("/test/approve/{id}", (string id, string? owner, PairingService pairing) =>
        Results.Json(pairing.Approve(id, owner ?? "discord-test-owner")));
    app.MapPost("/test/drop-connections", () =>
    {
        foreach (var context in sockets.Values) context.Abort();
        return Results.Ok();
    });
    app.MapPost("/test/agent/{sender}", async (string sender, AgentRequest request, AgentRouter router) =>
    {
        try { return Results.Json(await router.SubmitAsync(new(sender, 123), request)); }
        catch (AgentRequestException error) { return Results.Json(new { error = error.Message }, statusCode: 400); }
    });
    app.MapGet("/test/agent/{sender}", async (string sender, SessionRegistry registry) => await registry.AvailableAsync(sender));
    // /spawn without Discord: the same AgentSpawner path, then the default worker the command would save.
    app.MapPost("/test/spawn/{sender}", async (string sender, TestSpawn request, AgentSpawner spawner, WorkerDefaults defaults) =>
    {
        try
        {
            var machine = spawner.ResolveMachine(sender, request.Machine);
            var outcome = await spawner.SpawnAsync(sender, machine, request.Request);
            if (request.DefaultChannelId is { } channel)
                await defaults.SetAsync(sender, channel, WorkerScope.Here, outcome.SessionId);
            return Results.Json(new { outcome.SessionId, outcome.Name, outcome.Harness, outcome.Model, outcome.Mode,
                outcome.ProjectId, machine = outcome.Machine.MachineName, outcome.McpReady, outcome.McpState });
        }
        catch (SpawnException error) { return Results.Json(new { error = error.Message, started = error.Started }, statusCode: 400); }
    });
    app.MapGet("/test/spawn-models/{sender}/{harness}", async (string sender, string harness, AgentSpawner spawner) =>
        (await spawner.ModelsAsync(sender, spawner.ResolveMachine(sender, null), harness)).Select(m => m.Id).ToArray());
    app.MapGet("/test/worker/{sender}/{channel}", async (string sender, ulong channel, WorkerDefaults defaults) =>
        (await defaults.ResolveAsync(sender, channel)).Session?.SessionId);
    app.MapGet("/test/agent-events", (TestAgentSink sink) => sink.Events.Select(x => new { destination = x.Destination, update = x.Update }).ToArray());
    app.MapGet("/test/chat-sent", (TestDiscordChat chat) => chat.Sent.ToArray());
    app.MapGet("/test/questions", (FakeQuestionDiscord questions) => questions.Posts.Select(x => new
    {
        channelId = x.Channel.Id, messageId = x.MessageId.ToString(), sessionId = x.Agent.SessionId,
        questionId = x.View.Id, text = x.View.Text, options = x.View.Options
    }).ToArray());
    app.MapPost("/test/question/{id}/answer/{user}", async (long id, string user, HttpRequest request,
        Swarm.Server.Questions.QuestionService questions) =>
    {
        using var reader = new StreamReader(request.Body);
        return Results.Json(await questions.AnswerAsync(id, user, user, await reader.ReadToEndAsync(), "test"));
    });
    app.MapGet("/test/overlap-warnings", (RecordingOverlapPublisher overlaps) => overlaps.Warnings.ToArray());
    await app.StartAsync();
    Console.WriteLine(app.Urls.Single());
    await app.WaitForShutdownAsync();
    return;
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

var commands = new ApplicationCommandService<ApplicationCommandContext, AutocompleteInteractionContext>();
commands.AddModules(typeof(PingCommand).Assembly);
var commandNames = commands.GetCommands().Select(command => command.Name).ToArray();
Console.WriteLine("Discovered Discord commands: " + string.Join(", ", commandNames));
Check(commandNames.Contains("ping"), "Ping command must be discoverable");
Check(commandNames.Contains("swarm-pair"), "Pairing command must be discoverable");
Check(commandNames.Contains("agent"), "Agent command must be discoverable");
Check(commandNames.Contains("swarm-disconnect"), "Disconnect command must be discoverable");
<<<<<<< Updated upstream
Check(!commandNames.Contains("work"), "/work is replaced by @swarm mentions");
Check(commandNames.Contains("workers"), "Workers command must be discoverable");
Check(commandNames.Contains("setup-worker"), "Setup-worker command must be discoverable");
Check(commandNames.Contains("track"), "Track command must be discoverable");
Check(commandNames.Contains("spawn"), "Spawn command must be discoverable");
Check(commandNames.Contains("digest"), "Digest command must be discoverable");
=======
>>>>>>> Stashed changes
Check(ProjectCommandAuthorization.CanManageProjectChannels(1, 2, (Permissions)0,
    [(3, "Admin")], [3]), "The Admin role can manage project channels");
Check(ProjectCommandAuthorization.CanManageProjectChannels(1, 2, (Permissions)0,
    [(3, "Owner")], [3]), "The Owner role can manage project channels");
Check(ProjectCommandAuthorization.CanManageProjectChannels(1, 2, Permissions.ManageChannels,
    [], []), "Manage Channels permission can manage project channels");
Check(ProjectCommandAuthorization.CanManageProjectChannels(1, 2, (Permissions)0,
    [(3, "Member")], [3]) == false, "Ordinary members cannot manage project channels");

var clock = new TestClock();
using var testDatabase = new TestDatabase();
await new CreateDatabase(testDatabase.Database).InitializeAsync();
var credentials = new CredentialRepository(testDatabase.Database);
var sessionData = new SessionRepository(testDatabase.Database);
var requestData = new WorkRequestRepository(testDatabase.Database);
var service = new PairingService(clock, credentials);
var first = service.Start("machine", "Laptop");
Check(await service.CompleteAsync(first.PairingId, first.Secret, "00000000") is null, "Must approve through Discord");
var code = service.Approve(first.PairingId, "owner")!;
Check(service.Approve(first.PairingId, "attacker") is null, "Cannot overwrite the verified Discord owner");
Check(await service.CompleteAsync(first.PairingId, "wrong-secret", code.Code) is null, "Code alone cannot claim pairing");
var issued = (await service.CompleteAsync(first.PairingId, first.Secret, code.Code))!;
var identity = (await service.AuthenticateAsync(issued.Token))!;
Check(identity.OwnerId == "owner", "Owner comes from Discord");
Check(await service.CompleteAsync(first.PairingId, first.Secret, code.Code) is null, "Code is single use");
var exhausted = service.Start("other", "Other");
var exhaustedCode = service.Approve(exhausted.PairingId, "owner")!;
for (int attempt = 0; attempt < 5; attempt++)
    Check(await service.CompleteAsync(exhausted.PairingId, exhausted.Secret, "wrong") is null, "Wrong code rejected");
Check(await service.CompleteAsync(exhausted.PairingId, exhausted.Secret, exhaustedCode.Code) is null, "Five attempts exhaust pairing");
var expired = service.Start("expired", "Expired");
var expiredCode = service.Approve(expired.PairingId, "owner")!;
clock.Now = clock.Now.AddMinutes(6);
Check(await service.CompleteAsync(expired.PairingId, expired.Secret, expiredCode.Code) is null, "Expired pairing rejected");
var replacement = service.Start("machine", "Laptop");
var replacementCode = service.Approve(replacement.PairingId, "owner")!;
Check(await service.CompleteAsync(replacement.PairingId, replacement.Secret, replacementCode.Code) is not null, "Re-pair succeeds");
Check(await service.AuthenticateAsync(issued.Token) is null, "Re-pair replaces old installation credential");

var registry = new SessionRegistry(sessionData);
var connectionA = Guid.NewGuid();
var connectionB = Guid.NewGuid();
var registration = new SessionRegistration(Guid.NewGuid(), "A", "project", "codex", "solo");
await registry.RegisterAsync(connectionA, identity, registration);
await registry.RegisterAsync(connectionB, identity, registration with { SessionId = Guid.NewGuid(), Name = "B" });
Check(registry.List("stranger").Length == 0, "Session list is owner scoped");
Check(!await registry.RemoveAsync(connectionB, registration.SessionId), "Another connection cannot unregister this session");
bool collisionRejected = false;
try { await registry.RegisterAsync(connectionB, identity with { MachineId = "another-machine" }, registration); }
catch (InvalidOperationException) { collisionRejected = true; }
Check(collisionRejected, "Another installation cannot take over a session ID");
await registry.DisconnectAsync(connectionA);
Check(registry.List("owner").Length == 1, "Disconnect affects only its own sessions");
await registry.RegisterAsync(connectionA, identity, registration);
await registry.RegisterAsync(connectionB, identity, registration);
await registry.DisconnectAsync(connectionA);
Check(registry.List("owner").Length == 2, "Old transport cleanup cannot remove a reconnected session");
// Availability and execution share exactly the same authorization predicate.
var controlled = registration with { SessionId = Guid.NewGuid(), Control = true };
await registry.RegisterAsync(connectionA, identity, controlled);
Check((await registry.AvailableAsync("owner")).Length == 1, "Owner can use controlled Solo session");
Check((await registry.AvailableAsync("stranger")).Length == 0, "Solo session is hidden from other users");
Check(await registry.FindAvailableAsync("stranger", controlled.SessionId) is null, "Forged Solo ID is rejected");
await registry.RegisterAsync(connectionA, identity, controlled with { Mode = "swarm" });
Check((await registry.AvailableAsync("stranger")).Length == 0,
    "Swarm session of an unprovisioned project stays owner only");
await registry.RegisterAsync(connectionA, identity, controlled with { Control = false });
Check((await registry.AvailableAsync("owner")).Length == 0, "Metadata-only registrations are not controllable");
Check(await registry.RemoveOwnedAsync("stranger", controlled.SessionId) is null, "Another Discord user cannot disconnect an owned session");
Check((await registry.RemoveOwnedAsync("owner", controlled.SessionId))?.SessionId == controlled.SessionId, "Owner can disconnect their own session");
Check(await registry.FindAvailableAsync("owner", controlled.SessionId) is null, "Disconnected session is removed from availability");

// Correlation binds replies to both the selected session and its authenticated transport.
var sink = new TestAgentSink();
var router = new AgentRouter(registry, sink, requestData);
await registry.RegisterAsync(connectionA, identity, controlled);
Guid routedId = Guid.Empty;
bool receiptForwarded = false;
router.Connect(connectionA, async (message, ct) =>
{
    var json = JsonSerializer.SerializeToElement(message, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    routedId = json.GetProperty("id").GetGuid();
    receiptForwarded = json.GetProperty("payload").GetProperty("promptMessageId").GetString() == "789";
    var reply = JsonSerializer.SerializeToElement(new { requestId = routedId,
        sessionId = controlled.SessionId, status = "queued" });
    await router.AcceptAsync(connectionB, "agent.reply", reply); // Wrong connection ignored.
    await router.AcceptAsync(connectionA, "agent.reply", reply);
}, () => true);
var accepted = await router.SubmitAsync(new("owner", 123, Prompt: "forged", PromptMessageId: 789), new(controlled.SessionId, "test"));
Check(accepted.RequestId == routedId && accepted.Status == "queued", "Reply is correlated");
await router.AcceptAsync(connectionB, "agent.event", JsonSerializer.SerializeToElement(new {
    requestId = routedId, sessionId = controlled.SessionId, status = "completed", output = "forged" }));
Check(sink.Events.IsEmpty, "Wrong transport cannot publish events");
await router.AcceptAsync(connectionA, "agent.event", JsonSerializer.SerializeToElement(new {
    requestId = routedId, sessionId = Guid.NewGuid(), status = "completed", output = "forged" }));
Check(sink.Events.IsEmpty, "Wrong session cannot publish events");
await registry.RegisterAsync(connectionA, identity, controlled with { Name = "Renamed after submission" });
await router.AcceptAsync(connectionA, "agent.event", JsonSerializer.SerializeToElement(new {
    requestId = routedId, sessionId = controlled.SessionId, status = "completed", output = "result",
    agent = new { agentName = "forged", ownerId = "attacker" }, prompt = "forged event prompt", promptMessageId = "999" }));
Check(sink.Events.Single().Update.Output == "result", "Result reaches the original destination");
Check(sink.Events.Single().Destination.Agent is { } attribution &&
    attribution.AgentName == controlled.Name && attribution.OwnerId == identity.OwnerId,
    "Automatic replies retain server-held identity from submission despite renames or forged client fields");
Check(receiptForwarded && sink.Events.Single().Destination is { Prompt: "test", PromptMessageId: 789 },
    "Replies retain the original prompt and receipt; event fields cannot override either");
router.Connect(connectionA, (_, _) => Task.CompletedTask, () => false);
bool revoked = false;
try { await router.SubmitAsync(new("owner", 123), new(controlled.SessionId, "test")); }
catch (AgentRequestException error) { revoked = error.Message == "session_offline"; }
Check(revoked, "Revoked credentials cannot receive requests on an idle socket");

var discord = new TestDiscordChat();
var chat = new DiscordChatService(registry, discord);
bool foreignChatRejected = false;
try { await chat.ExecuteAsync(connectionB, "discord.send", new(controlled.SessionId, "123", "forged"), default); }
catch (ChatException error) { foreignChatRejected = error.Message == "session_unavailable_or_not_allowed"; }
Check(foreignChatRejected && discord.Sent.IsEmpty, "Chat rejects another connection's session before accessing Discord");
foreach (var (before, after, expectedError) in new[] {
    ("3", "2", "invalid_request"), (null, "0", "invalid_discord_id"),
    (null, "18446744073709551616", "invalid_discord_id") })
{
    bool rejected = false;
    try { await chat.ExecuteAsync(connectionA, "discord.read",
        new(controlled.SessionId, "456", BeforeMessageId: before, AfterMessageId: after), default); }
    catch (ChatException error) { rejected = error.Message == expectedError; }
    Check(rejected, "Chat service must reject conflicting or invalid cursors");
}
await chat.ExecuteAsync(connectionA, "discord.send", new(controlled.SessionId, "456", "shared update", "42"), default);
Check(discord.Sent.Single().Attribution.SessionId == controlled.SessionId &&
    discord.Sent.Single().Attribution.OwnerId == identity.OwnerId && discord.Sent.Single().Content == "shared update",
    "Chat attribution comes from the server's session and is separate from the message body");
Check(discord.Sent.Single().ReplyTo == "42" && discord.Sent.Single().ChannelId == "456", "Thread reply retains destination and reference");
bool foreignReactionRejected = false;
try { await chat.ExecuteAsync(connectionB, "discord.react", new(controlled.SessionId, "456", MessageId: "5"), default); }
catch (ChatException error) { foreignReactionRejected = error.Message == "session_unavailable_or_not_allowed"; }
Check(foreignReactionRejected, "Reactions reject another connection's session");
var reacted = await chat.ExecuteAsync(connectionA, "discord.react", new(controlled.SessionId, "456", MessageId: "5"), default);
Check(reacted is ChatReacted { ChannelId: "456", MessageId: "5", Emoji: "👍" }, "Reactions default to thumbs up");
Console.WriteLine("Pairing and session ownership checks passed.");
await DiscordChatClientChecks.RunAsync();
await WorkspaceChecks.RunAsync();
await JiraChecks.RunAsync();
await DoneCleanupChecks.RunAsync();
await SessionLifecycleChecks.RunAsync();
await WorkerDefaultChecks.RunAsync();
await SwarmAccessChecks.RunAsync();
await SpawnChecks.RunAsync();
await SwarmMentionChecks.RunAsync();
await JiraMentionChecks.RunAsync();
await IssueThreadChecks.RunAsync(commands);
await AgentChannelChecks.RunAsync();
await OverlapChecks.RunAsync();
await DigestChecks.RunAsync();
await QuestionChecks.RunAsync();

sealed record TestSpawn(SpawnRequest Request, string? Machine = null, ulong? DefaultChannelId = null);

sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class TestAgentSink : IAgentEventSink
{
    public ConcurrentQueue<(AgentDestination Destination, AgentEvent Update)> Events { get; } = new();
    public ValueTask PublishAsync(AgentDestination destination, AgentEvent update)
    {
        Events.Enqueue((destination, update));
        return ValueTask.CompletedTask;
    }
}
