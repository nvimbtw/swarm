using System.Collections.Concurrent;
using System.Text.Json;
using Swarm.Server.Classi;
using Swarm.Server.Db.Repositories;

namespace Swarm.Server.Connections;

// Upravlja komunikacijo med strežnikom in agenti.
public sealed class AgentRouter(SessionRegistry registry, IAgentEventSink sink, WorkRequestRepository data)
{
    private sealed record Transport(Func<object, CancellationToken, Task> Send, Func<bool> Authenticated,
        InstallationIdentity? Identity, DateTimeOffset ConnectedAt);
    private sealed record PendingRequest(Guid ConnectionId, Guid SessionId, AgentDestination Destination,
        TaskCompletionSource<JsonElement> Acknowledgment, DateTimeOffset CreatedAt, bool Persistent,
        Guid? RequesterSessionId = null, Func<AgentEvent, Task>? OnFinished = null);

    /// <summary>A paired machine with a live connector socket, for <c>/spawn</c>.</summary>
    public sealed record ConnectedMachine(Guid ConnectionId, string MachineId, string MachineName);

    /// <summary>A request that a session is working on or has queued: who sent it and where results go.</summary>
    public sealed record InFlightRequest(Guid RequestId, string SenderId, ulong ChannelId, Guid? RequesterSessionId);

    private readonly ConcurrentDictionary<Guid, Transport> _connections = new();
    private readonly ConcurrentDictionary<Guid, PendingRequest> _pendingRequests = new();
    private readonly ConcurrentDictionary<Guid, (Guid ConnectionId, TaskCompletionSource<JsonElement> Reply)> _spawns = new();
    private readonly SemaphoreSlim _requestAdmission = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromHours(24);
    private const int MaxOutstandingRequests = 1000;
    private const int MaxRequestsPerConnection = 100;
    private const int MaxSpawnsPerConnection = 4;

    /// <param name="identity">The paired installation behind this socket; <c>/spawn</c> finds machines by it.</param>
    public void Connect(Guid connectionId, Func<object, CancellationToken, Task> send, Func<bool> authenticated,
        InstallationIdentity? identity = null) =>
        _connections[connectionId] = new(send, authenticated, identity, DateTimeOffset.UtcNow);

    /// <summary>The owner's connected machines (one entry per machine: its newest authenticated socket).</summary>
    public ConnectedMachine[] Machines(string ownerId) => _connections
        .Where(x => x.Value.Identity?.OwnerId == ownerId && x.Value.Authenticated())
        .GroupBy(x => x.Value.Identity!.MachineId)
        .Select(g => g.OrderByDescending(x => x.Value.ConnectedAt).First())
        .Select(x => new ConnectedMachine(x.Key, x.Value.Identity!.MachineId, x.Value.Identity.MachineName))
        .OrderBy(x => x.MachineName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.MachineId)
        .ToArray();

    /// <summary>
    /// Sends <c>agent.spawn</c> or <c>agent.spawn.options</c> to one installation and waits for its
    /// <c>agent.spawn.reply</c>. Owner only: the socket's paired Discord owner must be the sender.
    /// </summary>
    public async Task<JsonElement> SpawnExchangeAsync(string senderId, Guid connectionId, string type,
        IReadOnlyDictionary<string, object?> fields, TimeSpan timeout, CancellationToken ct = default)
    {
        if (type is not ("agent.spawn" or "agent.spawn.options")) throw new ArgumentException("Unknown spawn message", nameof(type));
        if (!_connections.TryGetValue(connectionId, out var transport) || !transport.Authenticated() ||
            transport.Identity is null) throw new AgentRequestException("machine_offline");
        // Never start a conversation on someone else's machine, in any mode.
        if (transport.Identity.OwnerId != senderId) throw new AgentRequestException("spawn_owner_only");
        if (_spawns.Values.Count(x => x.ConnectionId == connectionId) >= MaxSpawnsPerConnection)
            throw new AgentRequestException("installation_busy");

        var requestId = Guid.NewGuid();
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _spawns[requestId] = (connectionId, reply);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            var payload = new Dictionary<string, object?>(fields) { ["requestId"] = requestId, ["senderId"] = senderId };
            await transport.Send(new { version = 1, id = requestId, type, payload }, limit.Token);
            return await reply.Task.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // A start may still be running on the machine: the caller must check before retrying.
            throw new AgentRequestException(type == "agent.spawn" ? "spawn_unconfirmed_check_your_machine" : "machine_timed_out");
        }
        catch (System.Net.WebSockets.WebSocketException)
        {
            throw new AgentRequestException(type == "agent.spawn" ? "spawn_unconfirmed_check_your_machine" : "connection_lost");
        }
        finally { _spawns.TryRemove(requestId, out _); }
    }

    /// <summary>Accepts an <c>agent.spawn.reply</c> only from the socket the request was sent to.</summary>
    public void AcceptSpawnReply(Guid connectionId, JsonElement payload)
    {
        var id = payload.GetProperty("requestId").GetGuid();
        if (_spawns.TryGetValue(id, out var pending) && pending.ConnectionId == connectionId)
            pending.Reply.TrySetResult(payload.Clone());
    }

    public async Task DisconnectAsync(Guid connectionId)
    {
        _connections.TryRemove(connectionId, out _);
        foreach (var spawn in _spawns.Values.Where(x => x.ConnectionId == connectionId))
            spawn.Reply.TrySetException(new AgentRequestException("spawn_unconfirmed_check_your_machine"));
        foreach (var (requestId, request) in _pendingRequests.Where(x => x.Value.ConnectionId == connectionId).ToArray())
        {
            if (!_pendingRequests.TryRemove(requestId, out _)) continue;
            request.Acknowledgment.TrySetException(new AgentRequestException("connection_lost_delivery_unknown"));
            if (request.Persistent) await data.RecordRequestUpdateAsync(requestId, "unknown", error: "Connection lost; delivery state is unknown.");
            var lost = new AgentEvent(requestId, request.SessionId, "unknown",
                Error: "Connection lost. Check the local conversation before resending; accepted work is not replayed.");
            await sink.PublishAsync(request.Destination, lost);
            Finished(request, lost);
        }
    }

    public Task<JsonElement> DescribeAsync(string senderId, Guid sessionId, CancellationToken ct = default) =>
        ExchangeAsync(senderId, sessionId, "agent.describe", null, new(senderId, 0), ct, null);

    public async Task NotifySessionDisconnectedAsync(Guid connectionId, Guid sessionId, CancellationToken ct = default)
    {
        if (!_connections.TryGetValue(connectionId, out var transport) || !transport.Authenticated()) return;
        try
        {
            await transport.Send(new { version = 1, id = Guid.NewGuid(), type = "session.disconnected", payload = new { sessionId } }, ct);
        }
        catch { /* Best-effort notification: the session is already removed from registry and database. */ }
    }

    /// <summary>Best-effort backend-initiated notice to one connector connection; no reply is expected.</summary>
    public async Task<bool> NotifyConnectionAsync(Guid connectionId, string type, object payload,
        CancellationToken ct = default)
    {
        if (!_connections.TryGetValue(connectionId, out var transport) || !transport.Authenticated()) return false;
        try
        {
            await transport.Send(new { version = 1, id = Guid.NewGuid(), type, payload }, ct);
            return true;
        }
        catch { return false; }
    }

    /// <summary>Requests queued for or running in <paramref name="sessionId"/>, oldest first.</summary>
    public InFlightRequest[] InFlight(Guid sessionId) => _pendingRequests
        .Where(x => x.Value.SessionId == sessionId && x.Value.Persistent)
        .OrderBy(x => x.Value.CreatedAt)
        .Select(x => new InFlightRequest(x.Key, x.Value.Destination.SenderId, x.Value.Destination.ChannelId,
            x.Value.RequesterSessionId))
        .ToArray();

    /// <summary>How many requests <paramref name="requesterSessionId"/> has sent that have not finished.</summary>
    public int OutstandingFrom(Guid requesterSessionId) =>
        _pendingRequests.Values.Count(x => x.RequesterSessionId == requesterSessionId);

    /// <param name="onFinished">Runs once, off the receive loop, when the request reaches a final state.</param>
    public async Task<AgentReply> SubmitAsync(AgentDestination destination, AgentRequest request,
        CancellationToken ct = default, Func<AgentEvent, Task>? onFinished = null)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 4000 ||
            request.Delivery is not ("queue" or "inject") || !ValidOptionalSetting(request.Model, 100) ||
            !ValidOptionalSetting(request.Reasoning, 40)) throw new AgentRequestException("invalid_request");

        var result = await ExchangeAsync(destination.SenderId, request.SessionId, "agent.submit", request, destination, ct,
            onFinished);
        return new(result.GetProperty("requestId").GetGuid(), result.GetProperty("status").GetString()!,
            result.TryGetProperty("error", out var error) ? error.GetString() : null);
    }

    private static bool ValidOptionalSetting(string? value, int max) => value is null ||
        (!string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl));

    private async Task<JsonElement> ExchangeAsync(string senderId, Guid sessionId, string type,
        AgentRequest? request, AgentDestination destination, CancellationToken ct, Func<AgentEvent, Task>? onFinished)
    {
        var access = await registry.CheckAccessAsync(senderId, sessionId, ct);
        if (!access.Allowed) throw new AgentRequestException(access.Code);
        var session = access.Session!;
        if (!_connections.TryGetValue(session.ConnectionId, out var transport) || !transport.Authenticated())
            throw new AgentRequestException("session_offline");

        var requestId = Guid.NewGuid();
        // Preserve the authenticated identity even if this session is renamed or disconnected before completion.
        destination = destination with { Agent = AgentAttribution.FromSession(session), Prompt = request?.Prompt };
        var pending = new PendingRequest(session.ConnectionId, sessionId, destination,
            new(TaskCreationOptions.RunContinuationsAsynchronously), DateTimeOffset.UtcNow, request is not null,
            request?.Requester?.SessionId, onFinished);
        await TrackRequestAsync(requestId, pending, ct);
        bool persisted = false;

        try
        {
            if (request is not null)
                await data.CreateWorkRequestAsync(requestId, senderId, request, ct, destination.ChannelId);
            persisted = request is not null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ReplyTimeout);
            await transport.Send(new
            {
                version = 1,
                id = requestId,
                type,
                payload = new
                {
                    requestId,
                    sessionId,
                    senderId,
                    channelId = destination.ChannelId.ToString(),
                    promptMessageId = destination.PromptMessageId?.ToString(),
                    prompt = request?.Prompt,
                    delivery = request?.Delivery,
                    model = request?.Model,
                    reasoning = request?.Reasoning,
                    // Absent for prompts from people. Lets the receiving agent see that another agent asked.
                    requestKind = request?.Requester?.Kind ?? request?.Kind,
                    requesterSessionId = request?.Requester?.SessionId,
                    requesterName = request?.Requester?.Name,
                    parentRequestId = request?.Requester?.ParentRequestId,
                    questionId = request?.QuestionId
                }
            }, timeout.Token);

            var response = await pending.Acknowledgment.Task.WaitAsync(timeout.Token);
            var status = response.GetProperty("status").GetString();
            bool awaitingCompletion = type == "agent.submit" && status is ("queued" or "injected");
            // A refused request was never accepted: its caller sees the reply, so no completion callback runs.
            if (!awaitingCompletion) _pendingRequests.TryRemove(requestId, out _);
            return response;
        }
        catch (OperationCanceledException)
        {
            if (persisted) await data.RecordRequestUpdateAsync(requestId, "unknown", error: "Delivery confirmation timed out.");
            _pendingRequests.TryRemove(requestId, out _);
            throw new AgentRequestException("delivery_unknown_check_local_conversation");
        }
        catch (System.Net.WebSockets.WebSocketException)
        {
            if (persisted) await data.RecordRequestUpdateAsync(requestId, "unknown", error: "Connection lost during delivery.");
            _pendingRequests.TryRemove(requestId, out _);
            throw new AgentRequestException("connection_lost_delivery_unknown");
        }
        catch
        {
            if (persisted) await data.RecordRequestUpdateAsync(requestId, "unknown", error: "Request failed before delivery was confirmed.");
            _pendingRequests.TryRemove(requestId, out _);
            throw;
        }
    }

    private async Task TrackRequestAsync(Guid requestId, PendingRequest request, CancellationToken ct)
    {
        await _requestAdmission.WaitAsync(ct);
        try
        {
            var expiredBefore = DateTimeOffset.UtcNow - RequestLifetime;
            foreach (var (expiredId, pending) in _pendingRequests.Where(x => x.Value.CreatedAt < expiredBefore).ToArray())
            {
                if (_pendingRequests.TryRemove(expiredId, out _))
                {
                    pending.Acknowledgment.TrySetException(new AgentRequestException("request_expired"));
                    if (pending.Persistent) await data.RecordRequestUpdateAsync(expiredId, "unknown", error: "Request expired.");
                    Finished(pending, new AgentEvent(expiredId, pending.SessionId, "unknown", Error: "request_expired"));
                }
            }
            if (_pendingRequests.Count >= MaxOutstandingRequests ||
                _pendingRequests.Values.Count(x => x.ConnectionId == request.ConnectionId) >= MaxRequestsPerConnection)
                throw new AgentRequestException("installation_busy");
            _pendingRequests[requestId] = request;
        }
        finally { _requestAdmission.Release(); }
    }

    public async Task AcceptAsync(Guid connectionId, string type, JsonElement payload)
    {
        var id = payload.GetProperty("requestId").GetGuid();
        var sessionId = payload.GetProperty("sessionId").GetGuid();
        if (!_pendingRequests.TryGetValue(id, out var pending) || pending.ConnectionId != connectionId ||
            pending.SessionId != sessionId) return;

        if (type == "agent.reply")
        {
            string status = payload.GetProperty("status").GetString() ?? "unknown";
            if (pending.Persistent) await data.RecordRequestUpdateAsync(id, status,
                error: payload.TryGetProperty("error", out var replyError) ? replyError.GetString() : null);
            pending.Acknowledgment.TrySetResult(payload.Clone());
            return;
        }

        var update = payload.Deserialize<AgentEvent>(JsonOptions)!;
        if (update.Status is not ("started" or "completed" or "failed" or "interrupted" or "unknown"))
            throw new JsonException("Invalid agent event");
        update = update with
        {
            Output = update.Output?[..Math.Min(update.Output.Length, 16000)],
            Error = update.Error?[..Math.Min(update.Error.Length, 400)]
        };
        if (pending.Persistent) await data.RecordRequestUpdateAsync(id, update.Status, update.Output, update.Error);
        if (update.Status != "started" && !_pendingRequests.TryRemove(id, out _)) return;
        await sink.PublishAsync(pending.Destination, update);
        if (update.Status != "started") Finished(pending, update);
    }

    /// <summary>Completion callbacks may submit new requests, so they never run on the socket receive loop.</summary>
    private static void Finished(PendingRequest pending, AgentEvent update)
    {
        if (pending.OnFinished is not { } callback) return;
        _ = Task.Run(async () =>
        {
            try { await callback(update); }
            catch { /* Best effort: the result is stored and was published to Discord already. */ }
        });
    }
}
