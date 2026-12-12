using Swarm.Server.Classi;

namespace DiscordBot.Commands;

/// <summary>
/// Server-added context for a prompt sent from a Discord channel or thread, such as the Jira issue a thread
/// tracks. <see cref="AgentPromptDelivery"/> asks for it on every <c>/agent</c> and <c>@swarm</c> prompt.
/// </summary>
public interface IPromptContextProvider
{
    /// <summary>Null when the channel adds nothing. Must answer quickly and never throw for ordinary failures.</summary>
    Task<PromptContext?> GetAsync(ulong channelId, CancellationToken ct);
}

/// <param name="Blocks">The context, richest first. Delivery prepends the first that fits beside the prompt.</param>
/// <param name="ReceiptNote">A short note for the public receipt when context was added.</param>
/// <param name="Submitted">Runs after the router answered with a request ID, whatever the status.</param>
/// <param name="Finished">Runs once when an accepted request reaches a final state.</param>
public sealed record PromptContext(IReadOnlyList<string> Blocks, string? ReceiptNote = null,
    Func<AgentReply, Task>? Submitted = null, Func<AgentEvent, Task>? Finished = null)
{
    public const int MaxPrompt = 4000;
    public const string Separator = "\n---\n";

    /// <summary>
    /// The prompt with the richest context block that fits in <see cref="MaxPrompt"/>. The person's prompt is
    /// never cut: context shrinks first and is left out when even the smallest block does not fit.
    /// <paramref name="within"/>, when given, rebuilds the prompt for a smaller budget (an <c>@swarm</c> reply
    /// shortens its quoted message so the issue context still fits); it may return a longer text when the
    /// person's own part alone exceeds the budget.
    /// </summary>
    public static (string Prompt, bool WithContext) Compose(PromptContext? context, string prompt,
        Func<int, string>? within = null)
    {
        foreach (var block in context?.Blocks ?? [])
        {
            int budget = MaxPrompt - block.Length - Separator.Length;
            if (budget <= 0) continue;
            var body = within?.Invoke(budget) ?? prompt;
            if (body.Length <= budget) return (block + Separator + body, true);
        }
        return (within?.Invoke(MaxPrompt) ?? prompt, false);
    }
}
