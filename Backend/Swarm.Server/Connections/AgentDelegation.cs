using System.Text;
using System.Text.Json;
using Swarm.Server.Classi;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Issues;

namespace Swarm.Server.Connections;

/// <summary>Fields of agent.list, agent.send and agent.result. SessionId is the calling (requesting) session.</summary>
public sealed record AgentToolRequest(Guid SessionId, Guid? TargetSessionId = null, string? Prompt = null,
    string? ChannelId = null, Guid? ParentRequestId = null, bool Notify = false, Guid? RequestId = null);

/// <summary>
/// Where agent requests are announced when neither the tool call nor the requester's current Discord request
/// names a channel and the requester's project has no #agents channel (SWARM_AGENT_CHANNEL_ID or
/// Swarm:AgentChannelId). 0 posts nothing in that case.
/// </summary>
public sealed record AgentDelegationOptions(ulong FallbackChannelId)
{
    public static AgentDelegationOptions From(IConfiguration configuration) =>
        new(ulong.TryParse(configuration["SWARM_AGENT_CHANNEL_ID"] ?? configuration["Swarm:AgentChannelId"],
            out var id) ? id : 0);
}

/// <summary>
/// Agent-to-agent requests. Both sessions must be in Swarm mode. A request is authorized for the requesting
/// session's owner and for every person the requester may currently be acting for (the senders of its queued
/// and running requests and of their parent chains), so an agent cannot carry someone's instructions to a
/// session that person may not prompt. Delivery, results and Discord publication reuse <see cref="AgentRouter"/>.
/// </summary>
public sealed class AgentDelegation(SessionRegistry registry, AgentRouter router, WorkRequestRepository data,
    IDiscordChat discord, AgentDelegationOptions options, ProjectAgentChannel agentsChannel)
{
    /// <summary>Agent hops allowed below the person who started a chain.</summary>
    public const int MaxDepth = 4;
    /// <summary>Unfinished agent requests one session may have sent.</summary>
    public const int MaxOutstanding = 10;
    private const int MaxPrompt = 4000;
    // Output travels back in one 64 KiB socket frame with its envelope.
    private const int MaxOutputJsonBytes = 40 * 1024;
    private static readonly HashSet<string> Final = ["completed", "failed", "interrupted", "unknown"];

    private sealed record Context(HashSet<string> Principals, Guid? Parent, IReadOnlyList<RequestLink> ParentChain,
        ulong ParentChannel);

    public async Task<object> ExecuteAsync(Guid connectionId, string kind, AgentToolRequest request, CancellationToken ct)
    {
        var requester = registry.FindConnected(connectionId, request.SessionId)
            ?? throw new AgentRequestException("session_unavailable_or_not_allowed");
        return kind switch
        {
            "agent.list" => await ListAsync(requester, ct),
            "agent.send" => await SendAsync(connectionId, requester, request, ct),
            "agent.result" => await ResultAsync(requester, request, ct),
            _ => throw new AgentRequestException("unknown_message_type")
        };
    }

    private async Task<object> ListAsync(RegisteredSession requester, CancellationToken ct)
    {
        RequireSwarm(requester);
        var context = await ResolveAsync(requester, null, ct);
        IEnumerable<RegisteredSession> sessions = await registry.AvailableAsync(requester.Identity.OwnerId, ct);
        foreach (var principal in context.Principals.Where(x => x != requester.Identity.OwnerId))
        {
            var allowed = (await registry.AvailableAsync(principal, ct)).Select(x => x.SessionId).ToHashSet();
            sessions = sessions.Where(x => allowed.Contains(x.SessionId));
        }
        return new
        {
            sessions = sessions
                .Where(x => x.Mode == "swarm" && x.SessionId != requester.SessionId)
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => new
                {
                    sessionId = x.SessionId,
                    name = x.Name,
                    harness = x.Harness,
                    projectId = x.ProjectId,
                    model = x.Model,
                    ownerId = x.Identity.OwnerId,
                    machineName = x.Identity.MachineName,
                    queuedOrRunning = router.InFlight(x.SessionId).Length
                })
                .ToArray()
        };
    }

    private async Task<object> SendAsync(Guid connectionId, RegisteredSession requester, AgentToolRequest request,
        CancellationToken ct)
    {
        RequireSwarm(requester);
        if (request.TargetSessionId is not { } targetId || targetId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > MaxPrompt)
            throw new AgentRequestException("invalid_request");
        if (targetId == requester.SessionId) throw new AgentRequestException("cannot_send_to_own_session");

        var context = await ResolveAsync(requester, request.ParentRequestId, ct);
        RegisteredSession? target = null;
        foreach (var principal in context.Principals.OrderBy(x => x != requester.Identity.OwnerId))
        {
            var access = await registry.CheckAccessAsync(principal, targetId, ct);
            if (!access.Allowed)
                throw new AgentRequestException(principal == requester.Identity.OwnerId
                    ? access.Code : "requesting_person_not_allowed_on_target");
            target ??= access.Session;
        }
        if (target!.Mode != "swarm") throw new AgentRequestException("target_session_not_in_swarm_mode");
        if (context.ParentChain.Any(x => x.TargetSessionId == targetId || x.RequesterSessionId == targetId))
            throw new AgentRequestException("agent_request_cycle");
        if (context.ParentChain.Count(x => x.RequesterSessionId is not null) + 1 > MaxDepth)
            throw new AgentRequestException("agent_request_depth_exceeded");
        if (router.OutstandingFrom(requester.SessionId) >= MaxOutstanding)
            throw new AgentRequestException("too_many_agent_requests");

        bool fallback = request.ChannelId is null && context.ParentChannel == 0;
        ulong channelId = request.ChannelId is not null ? ParseId(request.ChannelId)
            : fallback ? await FallbackChannelAsync(requester, ct) : context.ParentChannel;
        ChatChannel? channel = null;
        ChatSent? receipt = null;
        if (channelId != 0)
        {
            // The requester's owner must be able to post there, exactly as for discord_send_message.
            try { channel = await discord.GetChannelAsync(requester.Identity.OwnerId, channelId, write: true, ct); }
            catch (ChatException) when (fallback) { channelId = 0; } // An unusable default only skips the post.
        }
        if (channel is not null)
        {
            if (registry.FindConnected(connectionId, requester.SessionId) != requester)
                throw new AgentRequestException("session_unavailable_or_not_allowed");
            receipt = await discord.SendAgentRequestAsync(channel, AgentAttribution.FromSession(requester),
                target.Name, request.Prompt, ct);
        }

        AgentReply reply;
        try
        {
            reply = await router.SubmitAsync(
                new AgentDestination(requester.Identity.OwnerId, channelId,
                    PromptMessageId: receipt is null ? null : ulong.Parse(receipt.MessageId)),
                new AgentRequest(targetId, request.Prompt, "queue",
                    Requester: new(requester.SessionId, requester.Name, context.Parent)),
                ct, request.Notify ? update => NotifyAsync(requester, target, channelId, update) : null);
        }
        catch (AgentRequestException error) when (channel is not null && receipt is not null)
        {
            await ReportUndeliveredAsync(channel, receipt, requester, error.Message);
            throw;
        }
        if (reply.Status is not ("queued" or "injected") && channel is not null && receipt is not null)
            await ReportUndeliveredAsync(channel, receipt, requester, reply.Error ?? reply.Status);

        return new
        {
            requestId = reply.RequestId,
            status = reply.Status,
            error = reply.Error,
            target = new { sessionId = target.SessionId, name = target.Name },
            parentRequestId = context.Parent,
            channelId = channelId == 0 ? null : channelId.ToString(),
            receiptMessageId = receipt?.MessageId,
            receiptUrl = receipt?.Url,
            notify = request.Notify
        };
    }

    private async Task<object> ResultAsync(RegisteredSession requester, AgentToolRequest request, CancellationToken ct)
    {
        if (request.RequestId is not { } requestId)
        {
            var recent = await data.RecentSentAsync(requester.SessionId, 10, ct);
            return new
            {
                requests = recent.Select(x => new
                {
                    requestId = x.RequestId,
                    target = new { sessionId = x.TargetSessionId, name = x.TargetName },
                    status = x.Status,
                    done = Final.Contains(x.Status),
                    prompt = Excerpt(x.Prompt, 200),
                    createdAt = x.CreatedAt,
                    finishedAt = x.FinishedAt
                }).ToArray()
            };
        }
        var record = await data.GetSentRequestAsync(requestId, requester.SessionId, ct)
            ?? throw new AgentRequestException("agent_request_not_found");
        var (output, truncated) = FitOutput(record.Output);
        return new
        {
            requestId = record.RequestId,
            target = new { sessionId = record.TargetSessionId, name = record.TargetName },
            status = record.Status,
            done = Final.Contains(record.Status),
            error = record.Error,
            output,
            outputTruncated = truncated,
            parentRequestId = record.ParentRequestId,
            createdAt = record.CreatedAt,
            finishedAt = record.FinishedAt
        };
    }

    /// <summary>Wakes the requesting session with the outcome. It runs on the requester owner's authority.</summary>
    private async Task NotifyAsync(RegisteredSession requester, RegisteredSession target, ulong channelId,
        AgentEvent update)
    {
        string header = $"[Swarm agent result] Your request {update.RequestId} to agent \"{target.Name}\" " +
            $"(session {target.SessionId}) finished with status: {update.Status}.";
        string footer = "\n\nCall agent_get_result with this request ID for the full stored output.";
        string body = update.Output ?? (update.Error is null ? "(no output)" : "Error: " + update.Error);
        int budget = MaxPrompt - header.Length - footer.Length - 2;
        if (body.Length > budget)
        {
            body = body[^(budget - 1)..];
            if (char.IsLowSurrogate(body[0])) body = body[1..];
            body = "…" + body;
        }
        await router.SubmitAsync(new AgentDestination(requester.Identity.OwnerId, channelId),
            new AgentRequest(requester.SessionId, header + "\n\n" + body + footer, "queue",
                Requester: new(target.SessionId, target.Name, update.RequestId, "result")));
    }

    private async Task<Context> ResolveAsync(RegisteredSession requester, Guid? parentRequestId, CancellationToken ct)
    {
        var inFlight = router.InFlight(requester.SessionId);
        if (parentRequestId is { } given && inFlight.All(x => x.RequestId != given))
            throw new AgentRequestException("parent_request_not_active");
        Guid? parent = parentRequestId ?? (inFlight.Length == 1 ? inFlight[0].RequestId : null);
        var principals = new HashSet<string> { requester.Identity.OwnerId };
        IReadOnlyList<RequestLink> parentChain = [];
        foreach (var item in inFlight)
        {
            principals.Add(item.SenderId);
            var chain = await data.GetChainAsync(item.RequestId, ct);
            foreach (var link in chain) principals.Add(link.SenderId);
            if (item.RequestId == parent) parentChain = chain;
        }
        ulong channel = parent is { } id ? inFlight.First(x => x.RequestId == id).ChannelId : 0;
        return new(principals, parent, parentChain, channel);
    }

    private async Task ReportUndeliveredAsync(ChatChannel channel, ChatSent receipt, RegisteredSession requester,
        string code)
    {
        try
        {
            await discord.SendAsync(channel, $"Not delivered: `{code}`.", ulong.Parse(receipt.MessageId),
                AgentAttribution.FromSession(requester), CancellationToken.None);
        }
        catch { /* The requesting agent gets the error code either way. */ }
    }

    /// <summary>The requester's project #agents channel (created on first use), else the configured channel.</summary>
    private async Task<ulong> FallbackChannelAsync(RegisteredSession requester, CancellationToken ct) =>
        await agentsChannel.ResolveAsync(requester.ProjectId, ct) is var project and not 0
            ? project : options.FallbackChannelId;

    private static void RequireSwarm(RegisteredSession session)
    {
        if (session.Mode != "swarm") throw new AgentRequestException("agent_requests_need_swarm_mode");
    }

    private static (string? Output, bool Truncated) FitOutput(string? output)
    {
        if (output is null) return (null, false);
        bool truncated = false;
        // Keep the end: final answers come last.
        while (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(output)) > MaxOutputJsonBytes)
        {
            output = output[(output.Length / 2)..];
            if (output.Length > 0 && char.IsLowSurrogate(output[0])) output = output[1..];
            truncated = true;
        }
        return (output, truncated);
    }

    private static string Excerpt(string value, int max)
    {
        if (value.Length <= max) return value;
        int length = max - 1;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + "…";
    }

    private static ulong ParseId(string value) => value is { Length: > 0 and <= 20 } &&
        value.All(char.IsAsciiDigit) && ulong.TryParse(value, out var id) && id != 0
            ? id : throw new AgentRequestException("invalid_discord_id");
}
