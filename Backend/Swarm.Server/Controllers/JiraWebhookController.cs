using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Swarm.Server.Issues;

namespace Swarm.Server.Controllers;

/// <summary>
/// Jira Cloud issue webhooks (created/updated/deleted) keep the Discord embeds in step with changes made
/// directly in Jira. Every request must carry a valid X-Hub-Signature for JIRA_WEBHOOK_SECRET.
/// </summary>
[ApiController]
[Route("api/jira/webhook")]
public sealed class JiraWebhookController(JiraWebhookOptions options, JiraWebhookQueue queue,
    ILogger<JiraWebhookController> logger) : ControllerBase
{
    public const int MaxBody = 2 * 1024 * 1024;

    [HttpPost]
    [RequestSizeLimit(MaxBody)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        if (buffer.Length > MaxBody) return StatusCode(413);
        byte[] body = buffer.ToArray();

        switch (JiraWebhookSignature.Verify(options, body, Request.Headers[JiraWebhookSignature.Header].FirstOrDefault()))
        {
            case WebhookVerdict.NotConfigured:
                return StatusCode(503, new { error = "jira_webhook_not_configured" });
            case WebhookVerdict.MissingSignature:
            case WebhookVerdict.BadSignature:
                logger.LogWarning("Rejected a Jira webhook with a missing or wrong signature.");
                return Unauthorized(new { error = "invalid_signature" });
        }

        JiraWebhookEvent? delivery;
        try { delivery = JiraWebhookSignature.Parse(body); }
        catch (JsonException) { return BadRequest(new { error = "invalid_payload" }); }
        // Each delivery re-reads the issue from Jira, so retries and replays are harmless.
        if (delivery is not null && !queue.Enqueue(delivery))
            return StatusCode(503, new { error = "webhook_queue_full" });
        return Ok();
    }
}
