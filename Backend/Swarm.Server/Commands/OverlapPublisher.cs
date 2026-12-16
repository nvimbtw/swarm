using System.Threading.Channels;
using MessageFlags = NetCord.MessageFlags;
using NetCord.Rest;
using Swarm.Server.Connections;
using Swarm.Server.Issues;

namespace DiscordBot.Commands;

/// <summary>
/// Delivers overlap warnings outside the socket receive loop: a silent post in the project's #agents channel
/// and a <c>session.overlaps</c> notice to each affected connector. A full queue drops the item; the next
/// activity report recomputes the state.
/// </summary>
public sealed class OverlapPublisher(ProjectAgentChannel channels, RestClient rest, AgentRouter router,
    ILogger<OverlapPublisher> logger) : BackgroundService, IOverlapPublisher
{
    private readonly Channel<Func<CancellationToken, Task>> _work =
        Channel.CreateBounded<Func<CancellationToken, Task>>(new BoundedChannelOptions(256)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });

    public ValueTask WarnAsync(OverlapWarning warning)
    {
        if (!_work.Writer.TryWrite(ct => PostAsync(warning, ct)))
            logger.LogWarning("Overlap warning dropped: the publication queue is full.");
        return ValueTask.CompletedTask;
    }

    public ValueTask PushAsync(Guid connectionId, Guid sessionId, IReadOnlyList<SessionOverlap> overlaps)
    {
        _work.Writer.TryWrite(ct => router.NotifyConnectionAsync(connectionId, "session.overlaps",
            new { sessionId, overlaps }, ct));
        return ValueTask.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _work.Reader.ReadAllAsync(stoppingToken))
        {
            try { await item(stoppingToken); }
            catch (Exception error) when (error is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Overlap notice failed ({ErrorType}).", error.GetType().Name);
            }
        }
    }

    private async Task PostAsync(OverlapWarning warning, CancellationToken ct)
    {
        ulong channelId = await channels.ResolveAsync(warning.ProjectKey, ct);
        if (channelId == 0) return; // No category or Discord refused: the agents still see it in swarm_status.
        await rest.SendMessageAsync(channelId, new MessageProperties
        {
            Content = OverlapMessages.Warning(warning),
            AllowedMentions = AllowedMentionsProperties.None,
            Flags = MessageFlags.SuppressNotifications
        }, cancellationToken: ct);
    }
}
