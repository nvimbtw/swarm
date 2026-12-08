using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Swarm.Server.Issues;

/// <summary>`Jira:WebhookSecret` (appsettings) wins; otherwise JIRA_WEBHOOK_SECRET from the environment or .env.</summary>
public sealed record JiraWebhookOptions(string? Secret)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Secret);

    public static JiraWebhookOptions From(IConfiguration configuration) =>
        new(configuration["Jira:WebhookSecret"] ?? configuration["JIRA_WEBHOOK_SECRET"]);
}

public enum WebhookVerdict { Accepted, NotConfigured, MissingSignature, BadSignature }

/// <summary>
/// Jira Cloud admin webhooks registered with a secret send <c>X-Hub-Signature: sha256=&lt;hex&gt;</c>, an
/// HMAC-SHA256 of the raw request body keyed with the secret. Only that header is accepted: a secret in
/// the URL would end up in proxy and tunnel logs.
/// </summary>
public static class JiraWebhookSignature
{
    public const string Header = "X-Hub-Signature";
    public static readonly HashSet<string> IssueEvents = ["jira:issue_created", "jira:issue_updated", "jira:issue_deleted"];

    public static WebhookVerdict Verify(JiraWebhookOptions options, ReadOnlySpan<byte> body, string? header)
    {
        if (!options.IsConfigured) return WebhookVerdict.NotConfigured;
        if (string.IsNullOrWhiteSpace(header)) return WebhookVerdict.MissingSignature;
        int separator = header.IndexOf('=');
        if (separator <= 0 || !header[..separator].Trim().Equals("sha256", StringComparison.OrdinalIgnoreCase))
            return WebhookVerdict.BadSignature;
        byte[] given;
        try { given = Convert.FromHexString(header[(separator + 1)..].Trim()); }
        catch (FormatException) { return WebhookVerdict.BadSignature; }
        byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.Secret!), body);
        return CryptographicOperations.FixedTimeEquals(given, expected)
            ? WebhookVerdict.Accepted : WebhookVerdict.BadSignature;
    }

    public static string Sign(string secret, ReadOnlySpan<byte> body) =>
        "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>Null for events Swarm ignores; throws <see cref="JsonException"/> for malformed bodies.</summary>
    public static JiraWebhookEvent? Parse(ReadOnlySpan<byte> body)
    {
        using var document = JsonDocument.Parse(body.ToArray());
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("webhookEvent", out var kind) || kind.ValueKind != JsonValueKind.String ||
            !IssueEvents.Contains(kind.GetString()!) ||
            !root.TryGetProperty("issue", out var issue) || issue.ValueKind != JsonValueKind.Object)
            return null;
        string? Text(string name) => issue.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        string? id = Text("id"), key = Text("key");
        if (id is null && key is null) return null;
        return new JiraWebhookEvent(kind.GetString()!, id, key, issue.Clone());
    }
}

/// <summary>Jira wants a fast 200, so verified deliveries are queued and applied in the background.</summary>
public sealed class JiraWebhookQueue
{
    private readonly Channel<JiraWebhookEvent> queue = Channel.CreateBounded<JiraWebhookEvent>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    public bool Enqueue(JiraWebhookEvent delivery) => queue.Writer.TryWrite(delivery);
    public ChannelReader<JiraWebhookEvent> Reader => queue.Reader;
}

public sealed class JiraWebhookWorker(JiraWebhookQueue queue, IssueThreadService threads,
    ILogger<JiraWebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var delivery in queue.Reader.ReadAllAsync(stoppingToken))
        {
            try { await threads.HandleWebhookAsync(delivery, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogWarning(error, "Jira webhook {Event} for {Key} was not applied to Discord.",
                    delivery.Event, delivery.IssueKey);
            }
        }
    }
}
