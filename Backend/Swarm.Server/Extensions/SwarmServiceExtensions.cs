
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using NetCord.Hosting.Gateway;
using NetCord.Hosting.Services.ApplicationCommands;
using Swarm.Server.Classi;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Workspace;
using Swarm.Server.Jira;
using Swarm.Server.Issues;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Diagnostics;
using DiscordBot.Commands;

namespace Swarm.Server.Extensions;

public static class SwarmServiceExtensions
{
    public static IServiceCollection AddSwarmServices(this IServiceCollection services, IConfiguration configuration)
    {
        // HTTP storitve.
        services.AddControllers();
        services.AddOpenApi();
        services.AddAuthorization();

        // Baza in repositoryji.
        services.AddSingleton<DatabaseService>();
        services.AddSingleton<CreateDatabase>();
        services.AddSingleton<CredentialRepository>();
        services.AddSingleton<SessionRepository>();
        services.AddSingleton<WorkRequestRepository>();
        services.AddSingleton<WorkerDefaultRepository>();
        services.AddSingleton<ProjectProvisioning>();
        services.AddSingleton<IWorkspaceRepository, WorkspaceRepository>();
        services.AddSingleton<IWorkspaceDiscordPublisher, WorkspaceDiscordPublisher>();

        // Jira Cloud tracker (initiatives = Epics, work items = issues). Unset JIRA_* only disables those tools.
        services.AddSingleton(JiraOptions.From(configuration));
        services.AddHttpClient<JiraClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The tracker is a singleton; pooled-connection rotation replaces handler rotation.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);
        services.AddSingleton<IIssueTracker, JiraTracker>();

        // One Discord thread per Jira issue (#jira forum posts), refreshed by tool writes and Jira webhooks.
        services.AddSingleton<IIssueThreadDiscord, IssueThreadDiscordClient>();
        services.AddSingleton<IssueThreadService>();
        services.AddSingleton(JiraWebhookOptions.From(configuration));
        services.AddSingleton<JiraWebhookQueue>();
        services.AddHostedService<JiraWebhookWorker>();
        services.AddSingleton<WorkspaceService>();

        // Povezave in agenti.
        services.AddSingleton<ConnectionDiagnostics>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<PairingService>();
        services.AddSingleton<SessionRegistry>();
        services.AddSingleton<AgentRouter>();
        services.AddSingleton<AgentDelegation>();
        services.AddSingleton<ProjectAgentChannel>();
        services.AddSingleton(AgentDelegationOptions.From(configuration));
        services.AddSingleton<WorkerDefaults>();
        services.AddSingleton<IDiscordChat, DiscordChatClient>();
        services.AddSingleton<DiscordChatService>();
        // Overlap warnings: in-memory activity snapshots, quiet #agents posts and session.overlaps notices.
        services.AddSingleton<OverlapTracker>();
        services.AddSingleton<OverlapPublisher>();
        services.AddSingleton<IOverlapPublisher>(s => s.GetRequiredService<OverlapPublisher>());
        services.AddHostedService(s => s.GetRequiredService<OverlapPublisher>());

        // Discord publisher.
        services.AddSingleton<AgentDiscordPublisher>();
        services.AddSingleton<IAgentEventSink>(s =>
            s.GetRequiredService<AgentDiscordPublisher>());
        services.AddHostedService(s =>
            s.GetRequiredService<AgentDiscordPublisher>());

        // Discord Gateway in ukazi.
        services
            .AddDiscordGateway(options =>
            {
                if (configuration.GetValue<bool>("Discord:ReadMessageContent"))
                    options.Intents = (options.Intents ?? NetCord.Gateway.GatewayIntents.AllNonPrivileged)
                        | NetCord.Gateway.GatewayIntents.MessageContent;
            })
            .AddApplicationCommands<
                NetCord.ApplicationCommandInteraction,
                NetCord.Services.ApplicationCommands.ApplicationCommandContext,
                NetCord.Services.ApplicationCommands.AutocompleteInteractionContext>();

        // Omejitev zahtev za pairing.
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.AddPolicy("pairing", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 20,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0
                    }));
        });

        return services;
    }
}
