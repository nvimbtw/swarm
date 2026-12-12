using NetCord.Rest;
using Swarm.Server.Classi;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

/// <summary>
/// Where the public receipt for a prompt lives: the deferred interaction response for <c>/agent</c>, or a quiet
/// reply to the user's message for <c>@swarm</c>. <see cref="PostAsync"/> returns the receipt's message ID.
/// </summary>
public sealed record PromptReceiptTarget(
    Func<string, EmbedProperties, Task<ulong>> PostAsync,
    Func<string, Task> UpdateAsync);

/// <summary>
/// The one delivery path for <c>/agent</c> and <c>@swarm</c>: public receipt, then <see cref="AgentRouter"/>, whose
/// server-side access check stays authoritative and whose sink posts the result as a reply to the receipt.
/// </summary>
public sealed class AgentPromptDelivery(AgentRouter agents)
{
    /// <param name="receiptText">What the receipt shows; defaults to the prompt itself.</param>
    public async Task DeliverAsync(PromptReceiptTarget receipt, string userId, ulong channelId,
        RegisteredSession selected, string prompt, string? model = null, string? reasoning = null,
        string delivery = "queue", string? receiptText = null)
    {
        string content;
        var sessionId = selected.SessionId;
        try
        {
            // Create a visible receipt before delivery: even an instant completion
            // can reply to the exact prompt, and everyone in the conversation has context.
            var receiptId = await receipt.PostAsync("Sending request to the connected agent…",
                AgentMessagePresentation.PromptReceipt(selected.Name, receiptText ?? prompt, sessionId));
            var result = await agents.SubmitAsync(new(userId, channelId, PromptMessageId: receiptId),
                new(sessionId, prompt, delivery.ToLowerInvariant(), model, reasoning));
            content = result.Status switch
            {
                "queued" => $"Queued on the local connector. Request `{result.RequestId}`. " +
                    "The result will be posted in this channel. Approvals stay in the local harness.",
                "injected" => $"Injected into the active Codex turn. Request `{result.RequestId}`. " +
                    "The active turn’s result will be posted in this channel.",
                _ => $"Request `{result.RequestId}`: " + AgentMessagePresentation.ResultText(
                    new(result.RequestId, sessionId, result.Status, Error: result.Error))
            };
        }
        catch (AgentRequestException error) { content = $"Could not confirm delivery: {error.Message}"; }
        await receipt.UpdateAsync(content);
    }
}
