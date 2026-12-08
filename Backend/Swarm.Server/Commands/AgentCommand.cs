using Swarm.Server.Classi;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class AgentCommand(AgentRouter agents, SessionRegistry sessions) : ApplicationCommandModule<ApplicationCommandContext>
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
        // Refuse privately before the public deferred reply, so only the caller sees why.
        // AgentRouter repeats this check authoritatively when the prompt is delivered.
        var access = Guid.TryParse(session, out var sessionId)
            ? await sessions.CheckAccessAsync(Context.User.Id.ToString(), sessionId)
            : new SessionAccess(SessionAccessResult.Unavailable);
        if (!access.Allowed)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = access.Explanation,
                Flags = MessageFlags.Ephemeral,
                AllowedMentions = AllowedMentionsProperties.None
            }));
            return;
        }
        var selected = access.Session!;

        await RespondAsync(InteractionCallback.DeferredMessage());
        string content;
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
