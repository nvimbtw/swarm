using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class DisconnectCommand(AgentRouter agents, SessionRegistry sessions, OverlapTracker overlaps) : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("swarm-disconnect", "Disconnect one of your connected coding sessions")]
    public async Task Execute(
        [SlashCommandParameter(Name = "session", Description = "Your connected harness session",
            AutocompleteProviderType = typeof(OwnedSessionAutocomplete))] string session)
    {
        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        string content;
        var owned = SessionAutocompleteChoices.Resolve(sessions.List(Context.User.Id.ToString()), session);
        if (owned is null && !Guid.TryParse(session, out _))
        {
            content = "Choose one of your connected sessions.";
        }
        else
        {
            var removed = owned is null ? null : await sessions.RemoveOwnedAsync(Context.User.Id.ToString(), owned.SessionId);
            if (removed is null)
            {
                content = "Session was not found or belongs to another Discord user.";
            }
            else
            {
                await agents.NotifySessionDisconnectedAsync(removed.ConnectionId, removed.SessionId);
                await overlaps.ForgetAsync(removed.SessionId);
                content = $"Disconnected `{removed.Name.Replace("`", "'")}` (`{removed.Harness}` on `{removed.Identity.MachineName.Replace("`", "'")}`).";
            }
        }

        await ModifyResponseAsync(message =>
        {
            message.Content = content;
            message.AllowedMentions = AllowedMentionsProperties.None;
        });
    }
}
