using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

[SlashCommand("setup-worker", "Choose the default session that @swarm mentions send prompts to")]
public sealed class SetupWorkerCommand(SessionRegistry sessions, WorkerDefaults defaults)
    : ApplicationCommandModule<ApplicationCommandContext>
{
    [SubSlashCommand("set", "Save a default worker for this channel/thread or for everywhere")]
    public async Task Set(
        [SlashCommandParameter(Name = "session", Description = "Connected harness session",
            AutocompleteProviderType = typeof(AgentSessionAutocomplete))] string session,
        [SlashCommandParameter(Name = "scope", Description = "here = this channel or thread; everywhere = your personal default")]
            WorkerScope scope)
    {
        var user = Context.User.Id.ToString();
        var selected = SessionAutocompleteChoices.Resolve(await sessions.AvailableAsync(user), session);
        if (selected is null)
        {
            await ReplyAsync(Guid.TryParse(session, out _)
                ? "Not saved: that session is no longer connected or you may not use it. Pick one from the list."
                : "Not saved: choose a connected session from the list.");
            return;
        }
        await defaults.SetAsync(user, Context.Channel.Id, scope, selected.SessionId);
        await ReplyAsync($"Default worker {Where(scope)} is now `{WorkerDefaults.Safe(selected.Name)}`. " +
            "Mention `@swarm` with a prompt to send it there." + (scope == WorkerScope.Here
                ? " It takes precedence over your personal default in this channel."
                : " A default set for a specific channel or thread takes precedence."));
    }

    [SubSlashCommand("show", "Show your default workers for this channel/thread and everywhere")]
    public async Task Show()
    {
        var user = Context.User.Id.ToString();
        var (here, everywhere) = await defaults.GetAsync(user, Context.Channel.Id);
        var descriptions = new Dictionary<Guid, string>();
        foreach (var entry in new[] { here, everywhere })
            if (entry is not null) descriptions[entry.SessionId] = await defaults.DescribeAsync(user, entry);
        string Line(string label, Swarm.Server.Db.Repositories.WorkerDefaultEntry? entry, bool used) => entry is null
            ? $"• **{label}:** not set"
            : $"• **{label}:** `{WorkerDefaults.Safe(entry.SessionName)}` ({descriptions[entry.SessionId]})" +
              (used ? " ← used by `@swarm`" : "");
        await ReplyAsync(string.Join('\n',
            "Your default workers:",
            Line("Here (this channel)", here, here is not null),
            Line("Everywhere", everywhere, here is null && everywhere is not null),
            here is null && everywhere is null ? "Set one with `/setup-worker set`." : ""));
    }

    [SubSlashCommand("clear", "Remove your default worker for this channel/thread or for everywhere")]
    public async Task Clear(
        [SlashCommandParameter(Name = "scope", Description = "here = this channel or thread; everywhere = your personal default")]
            WorkerScope scope)
    {
        bool removed = await defaults.ClearAsync(Context.User.Id.ToString(), Context.Channel.Id, scope);
        await ReplyAsync(removed ? $"Cleared your default worker {Where(scope)}." : $"You had no default worker {Where(scope)}.");
    }

    private static string Where(WorkerScope scope) => scope == WorkerScope.Here ? "for this channel" : "for everywhere";

    private Task ReplyAsync(string content) =>
        RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
        {
            Content = content.TrimEnd(),
            Flags = MessageFlags.Ephemeral,
            AllowedMentions = AllowedMentionsProperties.None
        }));
}
