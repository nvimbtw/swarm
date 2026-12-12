using Swarm.Server.Classi;
using NetCord;
using NetCord.Rest;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

/// <summary>One footer format for explicit MCP posts and automatic request results.</summary>
public static class AgentMessagePresentation
{
    public sealed record Context(string OwnerName, string ChannelName, bool? IsThread);

    public static async Task<Context> ResolveAsync(RestClient rest, AgentAttribution agent, ulong channelId,
        CancellationToken ct, ChatChannel? knownChannel = null)
    {
        string ownerName = agent.OwnerId;
        string channelName = knownChannel?.Name ?? channelId.ToString();
        bool? isThread = knownChannel?.IsThread;
        // Names are for readability; immutable IDs below remain authoritative if lookups fail.
        try
        {
            if (ulong.TryParse(agent.OwnerId, out var ownerId))
            {
                var owner = await rest.GetUserAsync(ownerId, cancellationToken: ct);
                ownerName = owner.GlobalName is { Length: > 0 } name
                    ? $"{name} (@{owner.Username})" : $"@{owner.Username}";
            }
        }
        catch (Exception error) when (error is RestException or HttpRequestException) { }
        if (knownChannel is null)
        {
            try
            {
                if (await rest.GetChannelAsync(channelId, cancellationToken: ct) is TextGuildChannel channel)
                {
                    channelName = channel.Name;
                    isThread = channel is GuildThread;
                }
            }
            catch (Exception error) when (error is RestException or HttpRequestException) { }
        }
        return new(ownerName, channelName, isThread);
    }

    public static MessageProperties Create(string content, AgentAttribution agent, ulong channelId,
        Context context, Guid? requestId = null, string? status = null, int part = 1, int parts = 1,
        string? prompt = null)
    {
        string footer = Footer(agent, channelId, context);
        if (requestId is not null) footer += $"\nRequest: {requestId} · Status: {Label(status ?? "unknown", 40)}";
        if (parts > 1) footer += $" · Part {part}/{parts}";
        return new MessageProperties
        {
            Content = content,
            AllowedMentions = AllowedMentionsProperties.None,
            Embeds = [new EmbedProperties
            {
                Fields = prompt is null ? null : [new EmbedFieldProperties { Name = "In response to", Value = Excerpt(prompt, 800) }],
                Footer = new EmbedFooterProperties { Text = footer }
            }]
        };
    }

    private static string Footer(AgentAttribution agent, ulong channelId, Context context)
    {
        string location = context.IsThread switch { true => "Thread", false => "Channel", null => "Channel/thread" };
        return $"Agent: {Label(agent.AgentName, 80)} · Owner: {Label(context.OwnerName, 100)} ({agent.OwnerId})\n" +
            $"Harness: {Label(agent.Harness, 40)} · Project: {Label(agent.ProjectId, 100)} · Machine: {Label(agent.MachineName, 80)} ({agent.MachineId})\n" +
            $"Session: {agent.SessionId} · {location}: #{Label(context.ChannelName, 100)} ({channelId})";
    }

    /// <summary>One small embed per agent-to-agent request: "requester → target" and the quoted prompt.</summary>
    public static MessageProperties AgentRequest(AgentAttribution requester, string targetName, string prompt,
        ulong channelId, Context context) => new()
    {
        AllowedMentions = AllowedMentionsProperties.None,
        // A silent message: visible in the thread, but it doesn't notify anyone.
        Flags = MessageFlags.SuppressNotifications,
        Embeds = [new EmbedProperties
        {
            Title = $"{Label(requester.AgentName, 80)} → {Label(targetName, 80)}",
            Description = "\u201c" + Excerpt(prompt, 1000) + "\u201d",
            Footer = new EmbedFooterProperties { Text = Footer(requester, channelId, context) }
        }]
    };

    /// <summary>
    /// The public receipt for a prompt. Its footer names the target session, so replying to the receipt with
    /// <c>@swarm</c> reaches the same agent (see <see cref="SessionFromFooter"/>).
    /// </summary>
    public static EmbedProperties PromptReceipt(string agentName, string prompt, Guid? sessionId = null) => new()
    {
        Title = $"Request to {Label(agentName, 80)}",
        Description = prompt,
        Footer = sessionId is { } id ? new EmbedFooterProperties { Text = $"Session: {id}" } : null
    };

    /// <summary>
    /// The session named by a Swarm attribution or receipt footer (<c>Session: &lt;guid&gt;</c> at a line start).
    /// Only meaningful on messages the bot itself authored: anyone else can type the same text.
    /// </summary>
    public static Guid? SessionFromFooter(string? footer)
    {
        if (string.IsNullOrEmpty(footer)) return null;
        foreach (var line in footer.Split('\n'))
            if (line.StartsWith("Session: ", StringComparison.Ordinal) && line.Length >= 45 &&
                Guid.TryParseExact(line.AsSpan(9, 36), "D", out var id))
                return id;
        return null;
    }

    public static string ResultText(AgentEvent update)
    {
        var content = string.IsNullOrWhiteSpace(update.Output) ? update.Status switch
        {
            "completed" => "The agent completed this request.",
            "interrupted" => "The agent was interrupted before completing this request.",
            "unknown" => "Swarm could not confirm delivery. The agent may still be working on this request.",
            _ => "The agent could not complete this request."
        } : update.Output;
        if (!string.IsNullOrEmpty(update.Error)) content += "\n\n" + (update.Error switch
        {
            "native_queue_check_local_codex" or "native_queue_check_local_codex_start" =>
                "Codex accepted the queued prompt, but Swarm could not identify its turn. Check the local conversation before resending it.",
            "delivery_unknown" or "codex_connection_lost" =>
                "The connection was lost before confirmation. Check the local conversation before resending this prompt.",
            "unsupported_delivery_use_queue" => "This harness supports Queue delivery.",
            "unsupported_model_or_reasoning" => "The selected session does not support these model or reasoning options.",
            "t3_waiting_for_local_input" => "T3 Code is waiting for local input. Open the thread to continue.",
            "claude_reply_unknown_check_local_session" =>
                "Swarm received no final reply from Claude Code. Check the local conversation before resending.",
            _ => update.Error
        });
        return content;
    }

    private static string Excerpt(string value, int max)
    {
        if (value.Length <= max) return value;
        int length = max - 1;
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length] + "…";
    }

    public static IReadOnlyList<string> Split(string content)
    {
        var parts = new List<string>();
        for (int offset = 0; offset < content.Length;)
        {
            int length = Math.Min(1800, content.Length - offset);
            if (offset + length < content.Length && char.IsHighSurrogate(content[offset + length - 1])) length--;
            parts.Add(content.Substring(offset, length));
            offset += length;
        }
        return parts;
    }

    private static string Label(string value, int max)
    {
        var text = string.Concat(value.Where(c => !char.IsControl(c)));
        int length = Math.Min(text.Length, max);
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }
}
