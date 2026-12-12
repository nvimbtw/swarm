using Microsoft.Data.Sqlite;
using Swarm.Server.Db;
using Swarm.Server.Jira;

namespace Swarm.Server.Digest;

/// <summary>
/// Records each Jira issue an agent session created or updated through the initiative/work-item tools, so the
/// daily digest can list them. The summary and link are kept as they were at the time; Jira stays the source
/// of truth for the issue itself.
/// </summary>
public static class IssueTouchLog
{
    public const int MaxSummary = 255;

    /// <summary>Best effort: a failure here never fails the Jira write that already succeeded.</summary>
    public static async Task RecordAsync(DatabaseService database, long projectId, Guid sessionId, string action,
        JiraItem item, CancellationToken ct, DateTimeOffset? at = null)
    {
        try
        {
            await using var connection = database.CreateConnection();
            await connection.OpenAsync(ct);
            await DatabaseQueries.ExecuteAsync(connection, null, """
                INSERT INTO IssueTouch (ProjectID, SessionID, JiraIssueKey, Summary, URL, Action, CreatedAt)
                VALUES ($project, $session, $key, $summary, $url, $action, $at);
                """, ct, ("$project", projectId), ("$session", sessionId.ToString()), ("$key", item.Key),
                ("$summary", item.Summary.Length <= MaxSummary ? item.Summary : item.Summary[..MaxSummary]),
                ("$url", string.IsNullOrEmpty(item.Url) ? null : item.Url), ("$action", action),
                ("$at", (at ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("O")));
        }
        catch (SqliteException) { /* The digest misses one line; the issue itself is in Jira. */ }
    }
}
