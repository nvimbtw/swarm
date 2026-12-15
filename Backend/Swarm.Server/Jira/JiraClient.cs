using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Swarm.Server.Workspace;

namespace Swarm.Server.Jira;

/// <summary>One Jira Cloud site for the whole backend. Secrets come from the environment or .env.</summary>
public sealed record JiraOptions(string? BaseUrl, string? Email, string? ApiToken)
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Email) && !string.IsNullOrWhiteSpace(ApiToken) &&
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    /// <summary>`Jira:*` (appsettings) wins; otherwise the JIRA_* environment variables that .env loads.</summary>
    public static JiraOptions From(IConfiguration configuration) => new(
        configuration["Jira:BaseUrl"] ?? configuration["JIRA_BASE_URL"],
        configuration["Jira:Email"] ?? configuration["JIRA_EMAIL"],
        configuration["Jira:ApiToken"] ?? configuration["JIRA_API_TOKEN"]);
}

public sealed record JiraIssueType(string Id, string Name, bool Subtask, int HierarchyLevel)
{
    public bool IsEpic => HierarchyLevel == 1 || Name.Equals("Epic", StringComparison.OrdinalIgnoreCase);
}

public sealed record JiraTransition(string Id, string Name, string ToStatus);

public sealed record JiraSearchPage(IReadOnlyList<JsonElement> Issues, string? NextPageToken);

/// <summary>
/// Thin typed client for the Jira Cloud REST API v3 (basic auth: email + API token).
/// Every failure becomes a <see cref="WorkspaceException"/> with a stable code for the agent.
/// </summary>
public sealed class JiraClient
{
    public static readonly string[] IssueFields =
        ["summary", "description", "issuetype", "status", "labels", "priority", "parent", "assignee",
         "created", "updated", "project"];

    private readonly HttpClient http;
    private readonly JiraOptions options;

    public JiraClient(HttpClient http, JiraOptions options)
    {
        this.http = http;
        this.options = options;
        if (!options.IsConfigured) return;
        http.BaseAddress = new Uri(options.BaseUrl!.TrimEnd('/') + "/");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Email}:{options.ApiToken}")));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public bool IsConfigured => options.IsConfigured;

    public string BrowseUrl(string key) => $"{options.BaseUrl!.TrimEnd('/')}/browse/{key}";

    public async Task<IReadOnlyList<JiraIssueType>> GetCreateIssueTypesAsync(string projectKey, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Get,
            $"rest/api/3/issue/createmeta/{Uri.EscapeDataString(projectKey)}/issuetypes?maxResults=100",
            null, "jira_project_not_found", ct);
        // The documented property is "issueTypes"; older responses used "values".
        if (!body.TryGetProperty("issueTypes", out var types) && !body.TryGetProperty("values", out types))
            return [];
        return types.EnumerateArray().Select(type => new JiraIssueType(
            Text(type, "id") ?? "", Text(type, "name") ?? "",
            type.TryGetProperty("subtask", out var subtask) && subtask.ValueKind == JsonValueKind.True,
            type.TryGetProperty("hierarchyLevel", out var level) && level.ValueKind == JsonValueKind.Number
                ? level.GetInt32() : 0)).ToList();
    }

    public async Task<string> CreateIssueAsync(JsonObject fields, CancellationToken ct)
    {
        var created = await SendAsync(HttpMethod.Post, "rest/api/3/issue",
            new JsonObject { ["fields"] = fields }, "jira_project_not_found", ct);
        return Text(created, "key") ?? throw new WorkspaceException("jira_unexpected_response");
    }

    public Task<JsonElement> GetIssueAsync(string key, CancellationToken ct) =>
        SendAsync(HttpMethod.Get,
            $"rest/api/3/issue/{Uri.EscapeDataString(key)}?fields={string.Join(',', IssueFields)}",
            null, "item_not_found", ct);

    public async Task EditIssueAsync(string key, JsonObject fields, JsonObject? update, CancellationToken ct)
    {
        var body = new JsonObject { ["fields"] = fields };
        if (update is not null) body["update"] = update;
        await SendAsync(HttpMethod.Put, $"rest/api/3/issue/{Uri.EscapeDataString(key)}", body, "item_not_found", ct);
    }

    public async Task<IReadOnlyList<JiraTransition>> GetTransitionsAsync(string key, CancellationToken ct)
    {
        var body = await SendAsync(HttpMethod.Get,
            $"rest/api/3/issue/{Uri.EscapeDataString(key)}/transitions", null, "item_not_found", ct);
        if (!body.TryGetProperty("transitions", out var transitions)) return [];
        return transitions.EnumerateArray().Select(transition => new JiraTransition(
            Text(transition, "id") ?? "", Text(transition, "name") ?? "",
            transition.TryGetProperty("to", out var to) ? Text(to, "name") ?? "" : "")).ToList();
    }

    public async Task TransitionAsync(string key, string transitionId, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, $"rest/api/3/issue/{Uri.EscapeDataString(key)}/transitions",
            new JsonObject { ["transition"] = new JsonObject { ["id"] = transitionId } }, "item_not_found", ct);

    /// <summary>Permanently deletes an issue in Jira. Issues with subtasks are kept by Jira.</summary>
    public async Task DeleteIssueAsync(string key, CancellationToken ct) =>
        await SendAsync(HttpMethod.Delete, $"rest/api/3/issue/{Uri.EscapeDataString(key)}", null, "item_not_found", ct);

    public async Task<JiraSearchPage> SearchAsync(string jql, int limit, string? pageToken, CancellationToken ct)
    {
        var request = new JsonObject
        {
            ["jql"] = jql,
            ["maxResults"] = limit,
            ["fields"] = new JsonArray(IssueFields.Where(field => field != "description")
                .Select(field => (JsonNode)field).ToArray())
        };
        if (pageToken is not null) request["nextPageToken"] = pageToken;
        var body = await SendAsync(HttpMethod.Post, "rest/api/3/search/jql", request, "jira_project_not_found", ct);
        var issues = body.TryGetProperty("issues", out var array)
            ? array.EnumerateArray().Select(issue => issue.Clone()).ToList() : [];
        bool last = body.TryGetProperty("isLast", out var isLast) && isLast.ValueKind == JsonValueKind.True;
        string? next = last ? null : Text(body, "nextPageToken");
        return new JiraSearchPage(issues, string.IsNullOrEmpty(next) ? null : next);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonNode? body,
        string notFoundCode, CancellationToken ct)
    {
        if (!options.IsConfigured) throw new WorkspaceException("jira_not_configured");
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct); }
        catch (HttpRequestException) { throw new WorkspaceException("jira_unavailable"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new WorkspaceException("jira_unavailable"); }
        using (response)
        {
            string text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                if (string.IsNullOrWhiteSpace(text)) return default;
                try { return JsonDocument.Parse(text).RootElement.Clone(); }
                catch (JsonException) { throw new WorkspaceException("jira_unexpected_response"); }
            }
            string? detail = ErrorDetail(text);
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new WorkspaceException("jira_unauthorized",
                    "check JIRA_EMAIL and JIRA_API_TOKEN"),
                HttpStatusCode.Forbidden => new WorkspaceException("jira_forbidden", detail),
                HttpStatusCode.NotFound => new WorkspaceException(notFoundCode, detail),
                HttpStatusCode.TooManyRequests => new WorkspaceException("jira_rate_limited"),
                HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity =>
                    new WorkspaceException("jira_rejected_request", detail),
                _ => new WorkspaceException("jira_unavailable")
            };
        }
    }

    /// <summary>Jira error bodies: {"errorMessages":[...],"errors":{"field":"message"}}.</summary>
    private static string? ErrorDetail(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var parts = new List<string>();
            if (root.TryGetProperty("errorMessages", out var messages) && messages.ValueKind == JsonValueKind.Array)
                parts.AddRange(messages.EnumerateArray().Select(message => message.ToString()));
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                parts.AddRange(errors.EnumerateObject().Select(error => $"{error.Name}: {error.Value}"));
            string joined = string.Join("; ", parts.Where(part => part.Length > 0));
            return joined.Length == 0 ? null : joined.Length > 500 ? joined[..500] : joined;
        }
        catch (JsonException) { return null; }
    }

    internal static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
