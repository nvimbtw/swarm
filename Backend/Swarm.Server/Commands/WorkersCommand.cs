using NetCord;
using NetCord.Rest;
using NetCord.Services.ApplicationCommands;
using Swarm.Server.Connections;

namespace DiscordBot.Commands;

public sealed class WorkersCommand(WorkerDefaults defaults) : ApplicationCommandModule<ApplicationCommandContext>
{
    [SlashCommand("workers", "Show who has which default worker in this channel or thread")]
    public async Task Execute()
    {
        var text = Format(await defaults.ListAsync(Context.User.Id.ToString(), Context.Channel.Id));
        await RespondAsync(InteractionCallback.Message(new InteractionMessageProperties
        {
            Content = text,
            Flags = MessageFlags.Ephemeral,
            AllowedMentions = AllowedMentionsProperties.None
        }));
    }

    /// <summary>
    /// Only visible rows are listed. Defaults pointing at sessions the viewer couldn't prompt are omitted entirely
    /// (not even counted), so the listing reveals nothing the viewer couldn't already find with <c>/agent</c>.
    /// </summary>
    public static string Format(IReadOnlyList<WorkerListing> listings)
    {
        var here = listings.Where(x => x.Scope == WorkerScope.Here && x.Visible).ToArray();
        var personal = listings.FirstOrDefault(x => x.Scope == WorkerScope.Everywhere);
        var lines = new List<string> { "**Default workers in this channel/thread** (used by `@swarm`)" };
        var footer = new[]
        {
            "**Your personal default (everywhere):** " + (personal is null ? "not set" : Describe(personal)),
            "-# Only sessions you could prompt are listed. A default here wins over a personal one."
        };
        if (here.Length == 0)
            lines.Add("• Nobody you can see has one here. `/setup-worker set scope:here` sets yours.");
        // Discord messages hold 2000 characters; keep room for the footer and a "more" line.
        int budget = 1900 - footer.Sum(line => line.Length + 1) - lines[0].Length;
        for (int index = 0; index < here.Length; index++)
        {
            var line = $"• <@{here[index].UserId}> → {Describe(here[index])}";
            if ((budget -= line.Length + 1) < 0)
            {
                lines.Add($"• …and {here.Length - index} more.");
                break;
            }
            lines.Add(line);
        }
        lines.AddRange(footer);
        return string.Join('\n', lines);
    }

    private static string Describe(WorkerListing x)
    {
        var details = new[] { x.Harness, x.Model, x.MachineName is null ? null : "on " + x.MachineName }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => Clean(part!));
        return $"`{WorkerDefaults.Safe(x.SessionName)}` ({string.Join(" · ", details)}) — " +
            (x.Online ? "🟢 online" : "⚫ offline");
    }

    private static string Clean(string value) =>
        string.Concat(value.Where(c => !char.IsControl(c))).Replace("`", "'").Replace("*", "").Replace("_", "\\_");
}
