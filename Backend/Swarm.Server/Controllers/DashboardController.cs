using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Swarm.Server.Db;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

namespace Swarm.Server.Controllers;

[ApiController]
[Route("api/dashboard")]
public sealed class DashboardController(DatabaseService database, JiraClient jira) : ControllerBase
{
    [HttpGet("projects")]
    public async Task<IActionResult> Projects(CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key, Name, JiraProjectKey FROM Project WHERE JiraProjectKey IS NOT NULL ORDER BY Name;";
        var projects = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            projects.Add(new { key = reader.GetString(0), name = reader.GetString(1), jiraProjectKey = reader.GetString(2) });
        return Ok(projects);
    }

    [HttpGet("work/{projectKey}")]
    public async Task<IActionResult> Work(string projectKey, [FromQuery] int limit = 50,
        [FromQuery] string? pageToken = null, CancellationToken ct = default)
    {
        if (projectKey.Length is < 1 or > 100 || !Regex.IsMatch(projectKey, "^[A-Za-z0-9_-]+$") ||
            limit is < 1 or > 100 || pageToken is { Length: > 2048 })
            return BadRequest(new { error = "invalid_dashboard_request" });

        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name, JiraProjectKey FROM Project WHERE Key=$key AND JiraProjectKey IS NOT NULL;";
        command.Parameters.AddWithValue("$key", projectKey);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return NotFound(new { error = "project_not_found" });
        string projectName = reader.GetString(0);
        string jiraProjectKey = reader.GetString(1);
        await reader.DisposeAsync();

        try
        {
            var page = await jira.SearchAsync(
                $"project = \"{jiraProjectKey}\" ORDER BY created DESC", limit, pageToken, ct);
            return Ok(new
            {
                project = new { key = projectKey, name = projectName, jiraProjectKey },
                items = page.Issues.Select(issue => JiraTracker.ToItem(jira, issue, full: false)),
                nextPageToken = page.NextPageToken
            });
        }
        catch (WorkspaceException error) when (error.Code == "jira_not_configured")
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = error.Code });
        }
        catch (WorkspaceException error) when (error.Code.StartsWith("jira_", StringComparison.Ordinal))
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { error = error.Code });
        }
    }
}
