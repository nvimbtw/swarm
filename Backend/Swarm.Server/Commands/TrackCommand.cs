using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Issues;
using Swarm.Server.Workspace;

namespace DiscordBot.Commands;

/// <summary>
/// /track KEY: in a channel, finds or creates the issue's #jira forum post and links to it; inside a
/// thread, links that thread to the issue and posts (and pins) its embed there.
/// </summary>
public sealed class TrackCommand(IssueThreadService threads, ILogger<TrackCommand> logger)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("track", "Show a Jira issue in Discord: its #jira post, or link this thread to it")]
    public async Task Execute(
        [SlashCommandParameter(Name = "key", Description = "Jira issue key, such as PROJ-12",
            MinLength = 3, MaxLength = 120)] string key)
    {
        if (Context.Interaction.GuildId is not ulong guildId)
        {
            await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
            {
                Content = "This command can only be used inside a server.",
                Flags = MessageFlags.Ephemeral
            }));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage());
        TrackReply reply;
        try { reply = await threads.TrackAsync(guildId, Context.Channel.Id, Context.User.Id, key, default); }
        catch (WorkspaceException error)
        {
            reply = new(error.Code == "jira_forum_unavailable"
                ? "This project has no #jira forum and no saved Discord category. Run `/setup-project` again."
                : $"Could not track `{key}`: `{error.Code}`.", true);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "/track {Key} failed.", key);
            reply = new("Discord or Jira failed while tracking this issue. Try again in a moment.", true);
        }

        if (!reply.Private)
        {
            await ModifyResponseAsync(message =>
            {
                message.Content = reply.Message;
                message.AllowedMentions = AllowedMentionsProperties.None;
            });
            return;
        }
        // The deferred response is public, so refusals replace it with a message only the caller sees.
        await DeleteResponseAsync();
        await FollowupAsync(new InteractionMessageProperties
        {
            Content = reply.Message,
            Flags = MessageFlags.Ephemeral,
            AllowedMentions = AllowedMentionsProperties.None
        });
    }
}
