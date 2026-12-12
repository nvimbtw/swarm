using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Diagnostics;
using Swarm.Server.Workspace;
using Swarm.Server.Questions;
using Microsoft.Data.Sqlite;

namespace Swarm.Server.Controllers;

[ApiController]
public sealed class SessionSocketController(PairingService pairing, SessionRegistry registry, AgentRouter agents,
    DiscordChatService chat, WorkspaceService workspace, AgentDelegation delegation, QuestionService questions,
    ConnectionDiagnostics diagnostics, IHostApplicationLifetime lifetime,
    ILogger<SessionSocketController> logger,
    OverlapTracker overlaps) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [HttpGet("/ws/sessions")]
    public async Task Connect()
    {
        string authorization = Request.Headers.Authorization.ToString();
        var identity = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            ? await pairing.AuthenticateAsync(authorization[7..], HttpContext.RequestAborted) : null;
        if (identity is null) { Response.StatusCode = 401; return; }
        if (!HttpContext.WebSockets.IsWebSocketRequest) { Response.StatusCode = 400; return; }

        using var socket = await HttpContext.WebSockets.AcceptWebSocketAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            HttpContext.RequestAborted, lifetime.ApplicationStopping);
        var ct = cancellation.Token;
        Guid connectionId = diagnostics.OpenConnection();
        var buffer = new byte[64 * 1024 + 1];
        using var sendGate = new SemaphoreSlim(1, 1);
        bool credentialValid = true;
        var chatRequests = new List<Task>();
        agents.Connect(connectionId, SendCore, () => credentialValid, identity);
        try
        {
            await Send(new { type = "hello", version = 1, ownerId = identity.OwnerId });
            while (socket.State == WebSocketState.Open)
            {
                int count = 0;
                WebSocketReceiveResult received;
                do
                {
                    received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), ct);
                    if (received.MessageType == WebSocketMessageType.Close)
                    {
                        await Close(WebSocketCloseStatus.NormalClosure, "Disconnected");
                        return;
                    }
                    count += received.Count;
                    if (count > 64 * 1024 || received.MessageType != WebSocketMessageType.Text)
                    {
                        await Close(WebSocketCloseStatus.MessageTooBig, "Expected JSON text up to 64 KiB");
                        return;
                    }
                } while (!received.EndOfMessage);

                diagnostics.RecordReceived(connectionId);
                if (await pairing.AuthenticateAsync(authorization[7..], ct) is null)
                {
                    credentialValid = false;
                    await Close(WebSocketCloseStatus.PolicyViolation, "Credential replaced; reconnect");
                    return;
                }

                string? requestId = null;
                try
                {
                    using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
                    var message = document.RootElement;
                    requestId = message.GetProperty("id").GetString();
                    if (!PairingController.Valid(requestId, 100) || message.GetProperty("version").GetInt32() != 1)
                        throw new JsonException("Invalid envelope");

                    switch (message.GetProperty("type").GetString())
                    {
                        case "discord.channel":
                        case "discord.read":
                        case "discord.send":
                        case "discord.react":
                        case "discord.emojis":
                            chatRequests.RemoveAll(task => task.IsCompletedSuccessfully);
                            if (chatRequests.Count >= 16)
                            {
                                await Send(new { id = requestId, type = "error", error = "chat_busy" });
                                break;
                            }
                            var chatRequest = message.GetProperty("payload").Deserialize<ChatRequest>(JsonOptions)
                                ?? throw new JsonException("Invalid chat request");
                            chatRequests.Add(HandleChat(requestId!, message.GetProperty("type").GetString()!, chatRequest));
                            break;
                        case string workspaceKind when workspaceKind.StartsWith("workspace.", StringComparison.Ordinal):
                            chatRequests.RemoveAll(task => task.IsCompletedSuccessfully);
                            if (chatRequests.Count >= 16)
                            {
                                await Send(new { id = requestId, type = "error", error = "workspace_busy" });
                                break;
                            }
                            var workspaceRequest = message.GetProperty("payload").Deserialize<WorkspaceRequest>(JsonOptions)
                                ?? throw new JsonException("Invalid workspace request");
                            chatRequests.Add(HandleWorkspace(requestId!, workspaceKind, workspaceRequest));
                            break;
                        case "agent.list":
                        case "agent.send":
                        case "agent.result":
                            chatRequests.RemoveAll(task => task.IsCompletedSuccessfully);
                            if (chatRequests.Count >= 16)
                            {
                                await Send(new { id = requestId, type = "error", error = "agent_tools_busy" });
                                break;
                            }
                            var agentRequest = message.GetProperty("payload").Deserialize<AgentToolRequest>(JsonOptions)
                                ?? throw new JsonException("Invalid agent request");
                            chatRequests.Add(HandleAgentTool(requestId!, message.GetProperty("type").GetString()!, agentRequest));
                            break;
                        case "question.ask":
                            chatRequests.RemoveAll(task => task.IsCompletedSuccessfully);
                            if (chatRequests.Count >= 16)
                            {
                                await Send(new { id = requestId, type = "error", error = "question_busy" });
                                break;
                            }
                            var questionRequest = message.GetProperty("payload").Deserialize<QuestionAskRequest>(JsonOptions)
                                ?? throw new JsonException("Invalid question request");
                            chatRequests.Add(HandleQuestion(requestId!, questionRequest));
                            break;
                        case "agent.spawn.reply":
                            agents.AcceptSpawnReply(connectionId, message.GetProperty("payload"));
                            break;
                        case "agent.reply":
                        case "agent.event":
                            await agents.AcceptAsync(connectionId, message.GetProperty("type").GetString()!,
                                message.GetProperty("payload"));
                            break;
                        case "session.activity":
                            var activity = message.GetProperty("payload").Deserialize<ActivityReport>(JsonOptions)
                                ?? throw new JsonException("Invalid activity report");
                            var current = await overlaps.ReportAsync(connectionId, activity, ct);
                            await Send(current is null
                                ? new { id = requestId, type = "error", error = "session_unavailable_or_not_allowed" }
                                : new { id = requestId, type = "session.activity.recorded", payload = new { overlaps = current } });
                            break;
                        case "session.register":
                            var registration = message.GetProperty("payload").Deserialize<SessionRegistration>(JsonOptions);
                            if (registration is null || registration.SessionId == Guid.Empty ||
                                !PairingController.Valid(registration.Name, 80) ||
                                !PairingController.Valid(registration.ProjectId, 100) ||
                                !PairingController.Valid(registration.Harness, 40) ||
                                (registration.Model is not null && !PairingController.Valid(registration.Model, 100)) ||
                                registration.Mode is not ("solo" or "swarm")) throw new JsonException("Invalid session");
                            await Send(new
                            {
                                id = requestId,
                                type = "session.registered",
                                payload = await registry.RegisterAsync(connectionId, identity, registration, ct)
                            });
                            // Answers given while this session was offline are delivered now.
                            questions.DeliverPendingSoon(registration.SessionId);
                            // Solo sessions are never compared: drop any activity reported while in Swarm mode.
                            if (registration.Mode != "swarm") await overlaps.ForgetAsync(registration.SessionId);
                            break;
                        case "session.unregister":
                            Guid sessionId = message.GetProperty("payload").GetProperty("sessionId").GetGuid();
                            bool unregistered = await registry.RemoveAsync(connectionId, sessionId, ct);
                            if (unregistered) await overlaps.ForgetAsync(sessionId);
                            await Send(new { id = requestId, type = "session.unregistered", removed = unregistered });
                            break;
                        case "session.list":
                            await Send(new { id = requestId, type = "session.listed", payload = registry.List(identity.OwnerId) });
                            break;
                        case "ping":
                            await Send(new { id = requestId, type = "pong" });
                            break;
                        default:
                            await Send(new { id = requestId, type = "error", error = "unknown_message_type" });
                            break;
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or
                    KeyNotFoundException or FormatException)
                {
                    await Send(new { id = requestId, type = "error", error = "invalid_request" });
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (WebSocketException exception) { logger.LogDebug(exception, "Session connection ended."); }
        finally
        {
            await cancellation.CancelAsync();
            await Task.WhenAll(chatRequests);
            await registry.DisconnectAsync(connectionId);
            await overlaps.DisconnectAsync(connectionId);
            await agents.DisconnectAsync(connectionId);
            diagnostics.CloseConnection(connectionId);
        }

        Task Send(object message) => SendCore(message, ct);

        async Task HandleWorkspace(string id, string kind, WorkspaceRequest request)
        {
            object response;
            try
            {
                var result = await workspace.ExecuteAsync(connectionId, kind, request, ct);
                response = new { id, type = "workspace.result", payload = result };
            }
            catch (WorkspaceException error) { response = new { id, type = "error", error = error.Message }; }
            catch (SqliteException error)
            {
                logger.LogWarning("Workspace database request failed ({Code}).", error.SqliteErrorCode);
                response = new { id, type = "error", error = error.SqliteErrorCode == 19
                    ? "workspace_constraint_violation" : "workspace_database_unavailable" };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning("Workspace request failed ({ErrorType}).", error.GetType().Name);
                response = new { id, type = "error", error = "workspace_request_failed" };
            }
            try { await Send(response); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        }

        // Runs off the receive loop: a send waits for the target's acknowledgment, which may arrive on this socket.
        async Task HandleAgentTool(string id, string kind, AgentToolRequest request)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            object response;
            try
            {
                var result = await delegation.ExecuteAsync(connectionId, kind, request, timeout.Token);
                response = new { id, type = "agent.result", payload = result };
            }
            catch (Exception error) when (error is AgentRequestException or ChatException)
            {
                response = new { id, type = "error", error = error.Message };
            }
            catch (NetCord.Rest.RestException error)
            {
                response = new { id, type = "error", error = (int)error.StatusCode switch
                {
                    403 => "discord_access_denied", 404 => "discord_not_found", 429 => "discord_rate_limited",
                    _ => "discord_unavailable"
                } };
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException)
            {
                if (ct.IsCancellationRequested) return;
                response = new { id, type = "error", error = kind == "agent.send"
                    ? "agent_delivery_unknown_check_results" : "agent_request_timed_out" };
            }
            catch (Exception error)
            {
                logger.LogWarning("Agent tool request failed ({ErrorType}).", error.GetType().Name);
                response = new { id, type = "error", error = kind == "agent.send"
                    ? "agent_delivery_unknown_check_results" : "agent_request_failed" };
            }
            try { await Send(response); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        }

        async Task HandleQuestion(string id, QuestionAskRequest request)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            object response;
            try
            {
                var result = await questions.AskAsync(connectionId, request, timeout.Token);
                response = new { id, type = "question.result", payload = result };
            }
            catch (Exception error) when (error is QuestionException or ChatException)
            {
                response = new { id, type = "error", error = error.Message };
            }
            catch (NetCord.Rest.RestException error)
            {
                response = new { id, type = "error", error = (int)error.StatusCode switch
                {
                    403 => "discord_access_denied", 404 => "discord_not_found", 400 => "discord_invalid_request",
                    429 => "discord_rate_limited", _ => "question_delivery_unknown_check_discord"
                } };
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException)
            {
                if (ct.IsCancellationRequested) return;
                response = new { id, type = "error", error = "question_delivery_unknown_check_discord" };
            }
            catch (Exception error)
            {
                logger.LogWarning("Question request failed ({ErrorType}).", error.GetType().Name);
                response = new { id, type = "error", error = "question_delivery_unknown_check_discord" };
            }
            try { await Send(response); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        }

        async Task HandleChat(string id, string kind, ChatRequest request)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            object response;
            try
            {
                var result = await chat.ExecuteAsync(connectionId, kind, request, timeout.Token);
                response = new { id, type = "discord.result", payload = result };
            }
            catch (ChatException error) { response = new { id, type = "error", error = error.Message }; }
            catch (NetCord.Rest.RestException error)
            {
                response = new { id, type = "error", error = (int)error.StatusCode switch
                {
                    403 => "discord_access_denied", 404 => "discord_not_found",
                    400 => "discord_invalid_request", 429 => "discord_rate_limited",
                    _ => kind == "discord.send" ? "chat_delivery_unknown_check_discord" : "discord_unavailable"
                } };
            }
            catch (Exception error) when (error is OperationCanceledException or HttpRequestException)
            {
                if (ct.IsCancellationRequested) return;
                response = new { id, type = "error", error = kind == "discord.send"
                    ? "chat_delivery_unknown_check_discord" : "discord_unavailable" };
            }
            catch (Exception error)
            {
                logger.LogWarning("Discord chat request failed ({ErrorType}).", error.GetType().Name);
                response = new { id, type = "error", error = kind == "discord.send"
                    ? "chat_delivery_unknown_check_discord" : "discord_unavailable" };
            }
            try { await Send(response); }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException) { }
        }

        async Task SendCore(object message, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await sendGate.WaitAsync(timeout.Token);
            try
            {
                var started = Stopwatch.GetTimestamp();
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions),
                    WebSocketMessageType.Text, true, timeout.Token);
                diagnostics.RecordSent(connectionId, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            finally { sendGate.Release(); }
        }

        async Task Close(WebSocketCloseStatus status, string reason)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await sendGate.WaitAsync(timeout.Token);
            try { await socket.CloseOutputAsync(status, reason, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { socket.Abort(); }
            finally { sendGate.Release(); }
        }
    }
}
