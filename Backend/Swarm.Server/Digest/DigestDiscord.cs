using NetCord;
using NetCord.Rest;
using Swarm.Server.Issues;

namespace Swarm.Server.Digest;

/// <summary>Posts digest messages. Production uses <see cref="DigestDiscordClient"/>; tests use a fake.</summary>
public interface IDigestDiscord
{
    /// <summary>Sends one silent message with these embeds and returns its id.</summary>
    Task<ulong> PostAsync(ulong channelId, IReadOnlyList<IssueEmbed> embeds, CancellationToken ct);
}

public sealed class DigestDiscordClient(RestClient rest) : IDigestDiscord
{
    public async Task<ulong> PostAsync(ulong channelId, IReadOnlyList<IssueEmbed> embeds, CancellationToken ct) =>
        (await rest.SendMessageAsync(channelId, new MessageProperties
        {
            Embeds = embeds.Select(Render).ToList(),
            // One quiet message a day: visible in #agents, but it notifies and pings no one.
            Flags = MessageFlags.SuppressNotifications,
            AllowedMentions = AllowedMentionsProperties.None
        }, cancellationToken: ct)).Id;

    public static EmbedProperties Render(IssueEmbed embed) => new()
    {
        Title = embed.Title,
        Url = embed.Url,
        Description = embed.Description,
        Color = new Color(embed.Color),
        Fields = embed.Fields.Select(field => new EmbedFieldProperties
        {
            Name = field.Name, Value = field.Value, Inline = field.Inline
        }).ToList(),
        Footer = string.IsNullOrEmpty(embed.Footer) ? null : new EmbedFooterProperties { Text = embed.Footer },
        Timestamp = embed.Timestamp
    };
}
