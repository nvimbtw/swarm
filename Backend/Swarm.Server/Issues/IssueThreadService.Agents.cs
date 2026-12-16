using System.Collections.Concurrent;
using System.Text;
using Microsoft.Data.Sqlite;
using Swarm.Server.Db;
using Swarm.Server.Jira;

namespace Swarm.Server.Issues;

/// <summary>A Discord thread that tracks a Jira issue, as prompt context needs it.</summary>
public sealed record IssueThreadLink(long ProjectId, string Key, string JiraProject, long ThreadRowId, string Title,
    bool DeletedInJira);

/// <summary>
/// Which agents work on an issue. Prompts sent from an issue's thread are linked to it through
/// <c>WorkRequest.ThreadID</c>; the issue's embed lists the linked requests that are still queued or running
/// ("Agent working"), or the last one that finished. The field is computed from the database on every render,
/// so tool writes, webhooks and request updates all show the same state and never overwrite each other.
/// </summary>
public sealed partial class IssueThreadService
{
    public const string AgentWorkingField = "Agent working", AgentsWorkingField = "Agents working",
        LastAgentField = "Last agent";
    public const int MaxListedAgents = 5;
    private const string ActiveStatuses = "'queued','injected','started'";
    private const string RestartError = "Swarm restarted before the result arrived.";

    /// <summary>The issue each thread's embed shows, so a request update can re-render it without Jira.</summary>
    private readonly ConcurrentDictionary<long, (JiraItem Item, bool Deleted)> rendered = new();

    private void Remember(long threadRowId, JiraItem item, bool deleted) => rendered[threadRowId] = (item, deleted);

    /// <summary>The issue tracked by this Discord thread, or null. Reads only the database.</summary>
    public async Task<IssueThreadLink?> FindByDiscordThreadAsync(ulong threadId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT it.ProjectID, it.JiraIssueKey, COALESCE(p.JiraProjectKey, ''), t.ID, t.Title, it.DeletedInJiraAt
            FROM IssueThread it JOIN Thread t ON t.ID=it.ThreadID JOIN Project p ON p.ID=it.ProjectID
            WHERE t.DiscordThreadID=$thread AND t.DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$thread", threadId.ToString());
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4),
                !reader.IsDBNull(5))
            : null;
    }

    /// <summary>
    /// Links a submitted request to the issue thread it came from and refreshes the embed. Never throws.
    /// <paramref name="fresh"/> is the issue as just read from Jira, when that worked.
    /// </summary>
    public async Task LinkRequestAsync(long threadRowId, Guid requestId, JiraItem? fresh, bool refresh,
        CancellationToken ct)
    {
        try
        {
            await using (var connection = await OpenAsync(ct))
                await ExecuteAsync(connection, "UPDATE WorkRequest SET ThreadID=$thread WHERE ID=$id AND ThreadID IS NULL;",
                    ct, ("$thread", threadRowId), ("$id", requestId.ToString()));
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not link request {Request} to its issue thread.", requestId);
            return;
        }
        if (refresh) await RefreshAgentsAsync(threadRowId, fresh, ct);
    }

    /// <summary>
    /// Re-renders the issue embed of <paramref name="threadRowId"/> after a linked request changed. Uses the
    /// issue it last rendered (no Jira call); after a restart it reads the issue from Jira once. Never throws.
    /// </summary>
    public async Task RefreshAgentsAsync(long threadRowId, JiraItem? fresh, CancellationToken ct)
    {
        try
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var connection = await OpenAsync(ct);
                var link = (await FindLinksAsync(connection, "t.ID=$thread", ct, ("$thread", threadRowId)))
                    .FirstOrDefault();
                if (link is null) return;
                (JiraItem Item, bool Deleted) shown;
                if (fresh is not null) shown = (fresh, false);
                else if (rendered.TryGetValue(threadRowId, out var known)) shown = known;
                else if (!jira.IsConfigured) return;
                else shown = (JiraTracker.ToItem(jira, await jira.GetIssueAsync(link.Key, ct), full: false), false);
                // Only the embed changes: a request update never renames or retags the post.
                await RefreshAsync(connection, link, shown.Item, shown.Deleted, ct, syncPost: false);
            }
            finally { gate.Release(); }
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "The agent field of an issue embed (thread row {Thread}) was not updated.",
                threadRowId);
        }
    }

    /// <summary>
    /// At startup, before any connector reconnects: linked requests that were still queued or running can never
    /// report back (the router's in-memory state is gone), so they are marked <c>unknown</c>, like a lost
    /// connection. Returns the thread rows whose embeds should be refreshed.
    /// </summary>
    public async Task<IReadOnlyList<long>> FinishInterruptedRequestsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        var threads = new List<long>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT DISTINCT ThreadID FROM WorkRequest
                WHERE ThreadID IS NOT NULL AND FinishedAt IS NULL AND Status IN ('sending',{ActiveStatuses})
                ORDER BY ThreadID;
                """;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) threads.Add(reader.GetInt64(0));
        }
        if (threads.Count > 0)
            await DatabaseQueries.ExecuteAsync(connection, transaction, $"""
                INSERT INTO RequestEvent (RequestID, Kind, SummaryMarkdown, Error, CreatedAt)
                SELECT ID, 'unknown', 'unknown', $error, $now FROM WorkRequest
                WHERE ThreadID IS NOT NULL AND FinishedAt IS NULL AND Status IN ('sending',{ActiveStatuses});
                UPDATE WorkRequest SET Status='unknown', Error=COALESCE(Error, $error), FinishedAt=$now
                WHERE ThreadID IS NOT NULL AND FinishedAt IS NULL AND Status IN ('sending',{ActiveStatuses});
                """, ct, ("$error", RestartError), ("$now", Now()));
        transaction.Commit();
        return threads;
    }

    /// <summary>
    /// Startup: finishes the interrupted requests now, then refreshes their embeds in the background (Discord
    /// and Jira calls must not delay startup).
    /// </summary>
    public async Task RecoverAfterRestartAsync(CancellationToken ct)
    {
        IReadOnlyList<long> threads;
        try { threads = await FinishInterruptedRequestsAsync(ct); }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not finish issue-linked requests interrupted by the restart.");
            return;
        }
        if (threads.Count > 0)
            _ = Task.Run(async () =>
            {
                foreach (var thread in threads) await RefreshAgentsAsync(thread, null, CancellationToken.None);
            }, CancellationToken.None);
    }

    private sealed record LinkedRequest(string SessionId, string Agent, string Owner, string Status, string CreatedAt,
        string? FinishedAt);

    /// <summary>The agent field for a thread's embed; null when no request was ever linked to it.</summary>
    private static async Task<IssueEmbedField?> AgentFieldAsync(SqliteConnection connection, long threadRowId,
        CancellationToken ct)
    {
        var requests = new List<LinkedRequest>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT w.TargetSessionID, COALESCE(s.SessionName, 'agent'), COALESCE(u.DiscordUserID, ''), w.Status,
                       w.CreatedAt, w.FinishedAt
                FROM WorkRequest w LEFT JOIN Session s ON s.ID=w.TargetSessionID
                LEFT JOIN "User" u ON u.ID=s.OwnerUserID
                WHERE w.ThreadID=$thread ORDER BY w.CreatedAt, w.ID;
                """;
            command.Parameters.AddWithValue("$thread", threadRowId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                requests.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        }
        return AgentField(requests);
    }

    private static IssueEmbedField? AgentField(IReadOnlyList<LinkedRequest> requests)
    {
        // One line per agent: several queued prompts to the same session are one agent at work.
        var working = requests
            .Where(r => r.FinishedAt is null && r.Status is "queued" or "injected" or "started")
            .GroupBy(r => r.SessionId)
            .Select(g => (First: g.First(), Count: g.Count()))
            .ToList();
        if (working.Count > 0)
        {
            var value = new StringBuilder();
            foreach (var (first, count) in working.Take(MaxListedAgents))
            {
                if (value.Length > 0) value.Append('\n');
                value.Append(Who(first)).Append(" — since ").Append(When(first.CreatedAt));
                if (count > 1) value.Append($" · {count} requests");
            }
            if (working.Count > MaxListedAgents) value.Append($"\n+{working.Count - MaxListedAgents} more");
            return new(working.Count == 1 ? AgentWorkingField : $"{AgentsWorkingField} ({working.Count})",
                IssueEmbed.Clip(value.ToString(), 1024), Inline: false);
        }
        var last = requests.Where(r => r.FinishedAt is not null).MaxBy(r => r.FinishedAt, StringComparer.Ordinal);
        if (last is null) return null;
        string outcome = last.Status switch
        {
            "completed" => "completed",
            "failed" => "failed",
            "interrupted" => "interrupted",
            _ => "result unknown"
        };
        return new(LastAgentField, IssueEmbed.Clip($"{Who(last)} — {outcome} {When(last.FinishedAt!)}", 1024),
            Inline: false);
    }

    private static string Who(LinkedRequest request)
    {
        string name = "**" + IssueEmbed.Clip(Escape(request.Agent), 80) + "**";
        return ulong.TryParse(request.Owner, out _) ? $"{name} (<@{request.Owner}>)" : name;
    }

    /// <summary>A Discord relative timestamp; embeds render it in each reader's time zone and never ping.</summary>
    private static string When(string iso) =>
        DateTimeOffset.TryParse(iso, out var at) ? $"<t:{at.ToUnixTimeSeconds()}:R>" : "earlier";
}
