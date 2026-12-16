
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
using NetCord.Hosting.Services.ComponentInteractions;
using NetCord.Services.ComponentInteractions;
using Swarm.Server.Questions;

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
        services.AddHostedService<DocumentPublishRetryWorker>();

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
        services.AddSingleton(JiraDoneCleanupOptions.From(configuration));
        services.AddSingleton<JiraDoneCleanupService>();
        services.AddHostedService<JiraDoneCleanupWorker>();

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
        services.AddSingleton<AgentSpawner>();
        services.AddSingleton<IDiscordChat, DiscordChatClient>();
        services.AddSingleton<DiscordChatService>();
        // Overlap warnings: in-memory activity snapshots, quiet #agents posts and session.overlaps notices.
        services.AddSingleton<OverlapTracker>();
        services.AddSingleton<OverlapPublisher>();
        services.AddSingleton<IOverlapPublisher>(s => s.GetRequiredService<OverlapPublisher>());
        services.AddHostedService(s => s.GetRequiredService<OverlapPublisher>());

        // One delivery path for /agent and @swarm mentions.
        services.AddSingleton<AgentPromptDelivery>();
        // @swarm and /agent in a Jira issue's thread: issue context, request link and the embed's agent field.
        services.AddSingleton<IPromptContextProvider, IssuePromptContext>();
        services.AddSingleton<IMentionDiscord, DiscordMentionClient>();
        services.AddSingleton<SwarmMentionService>();

        // Ask-and-wait: questions posted by agents and answered from Discord.
        services.AddSingleton<QuestionRepository>();
        services.AddSingleton(QuestionOptions.From(configuration));
        services.AddSingleton<IQuestionDiscord, QuestionDiscordClient>();
        services.AddSingleton<QuestionService>();
        services.AddHostedService<QuestionExpiryWorker>();
        // Daily team digest in each project's #agents channel, and /digest on demand.
        services.AddSingleton(Swarm.Server.Digest.DigestOptions.From(configuration));
        services.AddSingleton<Swarm.Server.Digest.DigestRepository>();
        services.AddSingleton<Swarm.Server.Digest.IDigestDiscord, Swarm.Server.Digest.DigestDiscordClient>();
        services.AddSingleton<Swarm.Server.Digest.DigestService>();
        services.AddHostedService<Swarm.Server.Digest.DigestWorker>();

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
                // GuildMessages delivers @swarm mentions. Discord includes the text of messages that mention the
                // bot without the privileged MessageContent intent; that intent only adds other replied-to text.
                options.Intents = (options.Intents ?? NetCord.Gateway.GatewayIntents.AllNonPrivileged)
                    | NetCord.Gateway.GatewayIntents.GuildMessages;
                if (configuration.GetValue<bool>("Discord:ReadMessageContent"))
                    options.Intents |= NetCord.Gateway.GatewayIntents.MessageContent;
            })
            .AddGatewayHandler<SwarmMentionGatewayHandler>()
            .AddGatewayHandler<QuestionReplyGatewayHandler>()
            .AddApplicationCommands<
                NetCord.ApplicationCommandInteraction,
                NetCord.Services.ApplicationCommands.ApplicationCommandContext,
                NetCord.Services.ApplicationCommands.AutocompleteInteractionContext>()
            // Question buttons and the answer modal; their modules are added with the commands' assembly.
            .AddComponentInteractions<NetCord.ButtonInteraction, ButtonInteractionContext>()
            .AddComponentInteractions<NetCord.ModalInteraction, ModalInteractionContext>();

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
