using Swarm.Server.Classi;
using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class AgentCommand(SessionRegistry sessions, AgentPromptDelivery prompts)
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

    private Task RespondPrivatelyAsync(string content) =>
        RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
        {
            Content = content,
            Flags = MessageFlags.Ephemeral,
            AllowedMentions = AllowedMentionsProperties.None
        }));

    private async Task DeliverAsync(RegisteredSession selected, string prompt, string? model, string? reasoning,
        string delivery)
    {
        await RespondAsync(InteractionCallback.DeferredMessage());
        await prompts.DeliverAsync(new(
                async (content, receipt) => (await ModifyResponseAsync(message =>
                {
                    message.Content = content;
                    message.Embeds = [receipt];
                    message.AllowedMentions = AllowedMentionsProperties.None;
                })).Id,
                content => ModifyResponseAsync(message =>
                {
                    message.Content = content;
                    message.AllowedMentions = AllowedMentionsProperties.None;
                })),
            Context.User.Id.ToString(), Context.Channel.Id, selected, prompt, model, reasoning, delivery);
    }
}
