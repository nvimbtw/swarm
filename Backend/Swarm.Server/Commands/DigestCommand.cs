using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Digest;

namespace DiscordBot.Commands;

/// <summary>
/// /digest [date]: the daily agent digest of this channel's project, shown only to the caller. Active project
/// members only; the project is found from the channel (a saved project channel or the project's category).
/// </summary>
public sealed class DigestCommand(DigestService digests, ILogger<DigestCommand> logger)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("digest", "Show what this project's agents did on a day (only you see it)")]
    public async Task Execute(
        [SlashCommandParameter(Name = "date",
            Description = "YYYY-MM-DD, today or yesterday; a day covers the 24 hours before its digest time",
            MaxLength = 20)] string? date = null)
    {
        if (Context.Interaction.GuildId is not ulong guildId)
        {
            await RespondAsync(InteractionCallback.Message(Private("This command can only be used inside a server.")));
            return;
        }

        await RespondAsync(InteractionCallback.DeferredMessage(MessageFlags.Ephemeral));
        DigestReply reply;
        try { reply = await digests.ForChannelAsync(guildId, Context.Channel.Id, Context.User.Id, date, default); }
        catch (Exception error)
        {
            logger.LogWarning(error, "/digest failed.");
            reply = new("Could not build the digest. Try again in a moment.", []);
        }

        if (reply.Parts.Count == 0)
        {
            await ModifyResponseAsync(message =>
            {
                message.Content = reply.Message;
                message.AllowedMentions = AllowedMentionsProperties.None;
            });
            return;
        }
        await ModifyResponseAsync(message =>
        {
            message.Embeds = reply.Parts[0].Select(DigestDiscordClient.Render).ToList();
            message.AllowedMentions = AllowedMentionsProperties.None;
        });
        foreach (var part in reply.Parts.Skip(1))
            await FollowupAsync(new InteractionMessageProperties
            {
                Embeds = part.Select(DigestDiscordClient.Render).ToList(),
                Flags = MessageFlags.Ephemeral,
                AllowedMentions = AllowedMentionsProperties.None
            });
    }

    private static InteractionMessageProperties Private(string content) => new()
    {
        Content = content,
        Flags = MessageFlags.Ephemeral,
        AllowedMentions = AllowedMentionsProperties.None
    };
}
