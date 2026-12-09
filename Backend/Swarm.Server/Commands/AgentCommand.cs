using Swarm.Server.Classi;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class AgentCommand(AgentRouter agents, SessionRegistry sessions, WorkerDefaults defaults)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("agent", "Send a prompt to a connected coding session")]
    public async Task Execute(
        [SlashCommandParameter(Name = "session", Description = "Connected harness session",
            AutocompleteProviderType = typeof(AgentSessionAutocomplete))] string session,
        [SlashCommandParameter(Name = "prompt", Description = "Prompt to send to this session",
            MinLength = 1, MaxLength = 4000)] string prompt,
        [SlashCommandParameter(Name = "model", Description = "Model for this and subsequent queued turns",
            AutocompleteProviderType = typeof(AgentModelAutocomplete), MaxLength = 100)] string? model = null,
        [SlashCommandParameter(Name = "reasoning", Description = "Reasoning level supported by the selected model",
            AutocompleteProviderType = typeof(AgentReasoningAutocomplete), MaxLength = 40)] string? reasoning = null,
        [SlashCommandParameter(Name = "delivery", Description = "Queue by default; inject steers an active turn",
            AutocompleteProviderType = typeof(AgentDeliveryAutocomplete), MaxLength = 10)]
            string delivery = "queue")
    {
        var user = Context.User.Id.ToString();
        // Refuse privately before the public deferred reply, so only the caller sees why. A picked choice
        // is a session ID and gets the full Solo/Swarm explanation; typed text must name an offered session.
        // AgentRouter repeats the access check authoritatively when the prompt is delivered.
        var access = Guid.TryParse(session, out var sessionId)
            ? await sessions.CheckAccessAsync(user, sessionId)
            : SessionAutocompleteChoices.Resolve(await sessions.AvailableAsync(user), session) is { } typed
                ? new SessionAccess(SessionAccessResult.Allowed, typed)
                : null;
        if (access is not { Allowed: true })
        {
            // Nothing was sent, so this is not a delivery failure; only the caller needs to see why.
            await RespondPrivatelyAsync(access is null
                ? "Not sent: choose a connected session from the list (`choose_a_connected_session`)."
                : "Not sent: " + access.Explanation);
            return;
        }
        await DeliverAsync(access.Session!, prompt, model, reasoning, delivery);
    }

    [SlashCommand("work", "Send a prompt to your default worker (set it with /setup-worker)")]
    public async Task Work(
        [SlashCommandParameter(Name = "prompt", Description = "Prompt to send to your default worker",
            MinLength = 1, MaxLength = 4000)] string prompt,
        [SlashCommandParameter(Name = "model", Description = "Model for this and subsequent queued turns",
            AutocompleteProviderType = typeof(AgentModelAutocomplete), MaxLength = 100)] string? model = null,
        [SlashCommandParameter(Name = "reasoning", Description = "Reasoning level supported by the selected model",
            AutocompleteProviderType = typeof(AgentReasoningAutocomplete), MaxLength = 40)] string? reasoning = null,
        [SlashCommandParameter(Name = "delivery", Description = "Queue by default; inject steers an active turn",
            AutocompleteProviderType = typeof(AgentDeliveryAutocomplete), MaxLength = 10)]
            string delivery = "queue")
    {
        var resolved = await defaults.ResolveAsync(Context.User.Id.ToString(), Context.Channel.Id);
        if (resolved.Session is null)
        {
            await RespondPrivatelyAsync(resolved.Explanation);
            return;
        }
        await DeliverAsync(resolved.Session, prompt, model, reasoning, delivery);
    }

    private Task RespondPrivatelyAsync(string content) =>
        RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
        {
            Content = content,
            Flags = MessageFlags.Ephemeral,
            AllowedMentions = AllowedMentionsProperties.None
        }));

    // The one delivery path for /agent and /work: public receipt, then AgentRouter, whose server-side
    // check stays authoritative and whose sink posts the result with the attribution footer.
    private async Task DeliverAsync(RegisteredSession selected, string prompt, string? model, string? reasoning,
        string delivery)
    {
        await RespondAsync(InteractionCallback.DeferredMessage());
        string content;
        var sessionId = selected.SessionId;
        try
        {
            // Create a visible receipt before delivery: even an instant completion
            // can reply to the exact prompt, and everyone in the conversation has context.
            var receipt = await ModifyResponseAsync(message =>
            {
                message.Content = "Sending request to the connected agent…";
                message.Embeds = [AgentMessagePresentation.PromptReceipt(selected.Name, prompt)];
                message.AllowedMentions = AllowedMentionsProperties.None;
            });
            var result = await agents.SubmitAsync(new(Context.User.Id.ToString(), Context.Channel.Id,
                    PromptMessageId: receipt.Id),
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
        await ModifyResponseAsync(message =>
        {
            message.Content = content;
            message.AllowedMentions = AllowedMentionsProperties.None;
        });
    }
}
