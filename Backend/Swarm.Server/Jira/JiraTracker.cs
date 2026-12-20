using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Swarm.Server.Classi;
using Swarm.Server.Db;
using Swarm.Server.Digest;
using Swarm.Server.Issues;
using Swarm.Server.Workspace;

namespace Swarm.Server.Jira;

public sealed record JiraParent(string Key, string? Summary, string? Type);

public sealed record JiraItem(string Key, string Summary, string Type, string Status, string StatusCategory,
    IReadOnlyList<string> Labels, string? Priority, JiraParent? Parent, string? Assignee,
    string? Created, string? Updated, string Url, string? DescriptionMarkdown = null,
    bool? DescriptionTruncated = null, bool IsEpic = false, [property: JsonIgnore] string? JiraId = null,
    [property: JsonIgnore] string? UnabridgedDescription = null);

public sealed record JiraPage(IReadOnlyList<JiraItem> Items, string? NextPageToken);

/// <summary>
/// Maps the initiative/work-item tools onto the Swarm project's Jira project: initiatives are Epics,
/// work items are any other issue type (default Task), statuses are the project's workflow statuses.
/// Access is the same as for documents: the session's owner must be an active project member.
/// A create opens a Discord thread and an update refreshes the linked embed. A Discord
/// failure there is logged by <see cref="IssueThreadService"/> and never fails the Jira write.
/// </summary>
public sealed partial class JiraTracker(DatabaseService database, JiraClient jira, IssueThreadService? threads = null)
    : IIssueTracker
{
    public const int MaxDescription = 8000;
    private const string DefaultWorkItemType = "Task";

    public async Task<object> ExecuteAsync(RegisteredSession session, string entity, string action,
        WorkspaceRequest request, CancellationToken ct)
    {
        bool initiative = entity == "initiative";
        Validate(initiative, action, request);
        var (projectId, project) = await ResolveProjectAsync(session, ct);
        switch (action)
        {
            case "get": return new { item = await GetAsync(project, initiative, request.Key!, ct) };
            case "list": return await ListAsync(project, initiative, request, ct);
            case "thread": return await ThreadAsync(projectId, project, initiative, request.Key!, ct);
            case "create" or "update":
                var item = action == "create"
                    ? await CreateAsync(project, initiative, request, ct)
                    : await UpdateAsync(project, initiative, request, ct);
                if (threads is not null) await threads.AfterWriteAsync(projectId, item, action == "create", ct);
                await IssueTouchLog.RecordAsync(database, projectId, session.SessionId, action, item, ct);
                return new { item };
            default: throw new WorkspaceException("unknown_workspace_operation");
        }
    }

    private async Task<object> ThreadAsync(long projectId, string project, bool initiative, string key,
        CancellationToken ct)
    {
        if (threads is null) throw new WorkspaceException("discord_unavailable");
        var item = await GetAsync(project, initiative, key, ct);
        var thread = await threads.EnsureForumPostAsync(projectId, item, ct);
        return new { item = item with { DescriptionMarkdown = null, DescriptionTruncated = null }, thread };
    }

    private async Task<(long Id, string JiraProject)> ResolveProjectAsync(RegisteredSession session, CancellationToken ct)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync(ct);
        // Project labels are preferences, never grants. Membership is provisioned by the server operator.
        using var access = connection.CreateCommand();
        access.CommandText = """
            SELECT p.JiraProjectKey, p.ID FROM Project p
            JOIN Member m ON m.ServerID=p.ServerID
            JOIN "User" u ON u.ID=m.UserID
            WHERE p.Key=$key AND u.DiscordUserID=$owner AND m.LeftAt IS NULL;
            """;
        access.Parameters.AddWithValue("$key", session.ProjectId);
        access.Parameters.AddWithValue("$owner", session.Identity.OwnerId);
        await using var reader = await access.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new WorkspaceException("project_unavailable_or_not_allowed");
        string? jiraProject = reader[0] as string;
        if (!jira.IsConfigured) throw new WorkspaceException("jira_not_configured");
        if (string.IsNullOrWhiteSpace(jiraProject)) throw new WorkspaceException("jira_project_not_configured");
        return (reader.GetInt64(1), jiraProject);
    }

    private static void Validate(bool initiative, string action, WorkspaceRequest request)
    {
        void Require(bool condition, string? detail = null)
        {
            if (!condition) throw new WorkspaceException("invalid_workspace_request", detail);
        }
        Require(request.Id is null && request.Title is null && request.Markdown is null &&
            request.ExpectedVersion is null && request.AfterId == 0,
            "initiatives and work items use key, summary and description_markdown");
        if (action is "get" or "update" or "thread") Require(request.Key is not null && IssueKeyRegex().IsMatch(request.Key),
            "key must be a Jira issue key such as PROJ-12");
        if (action == "create") Require(!string.IsNullOrWhiteSpace(request.Summary), "summary is required");
        Require(request.Summary is null || (!string.IsNullOrWhiteSpace(request.Summary) && request.Summary.Length <= 255),
            "summary must be 1-255 characters");
        Require(request.DescriptionMarkdown is not { Length: > MaxDescription },
            $"description_markdown is limited to {MaxDescription} characters");
        Require(request.Limit is >= 1 and <= 20 && request.Query is not { Length: > 200 } &&
            request.PageToken is not { Length: > 4096 }, "invalid list paging or query");
        foreach (string? name in new[] { request.Type, request.Status, request.Priority })
            Require(name is null || (!string.IsNullOrWhiteSpace(name) && name.Length <= 100),
                "type, status and priority are Jira names of at most 100 characters");
        if (request.Labels is { } labels)
            Require(labels.Count <= 20 && labels.All(label => label is { Length: > 0 and <= 255 } && !label.Any(char.IsWhiteSpace)),
                "labels are at most 20 non-empty words without spaces");
        Require(request.InitiativeKey is null || IssueKeyRegex().IsMatch(request.InitiativeKey),
            "initiative_key must be a Jira issue key such as PROJ-3");
        Require(!(request.ClearInitiative && request.InitiativeKey is not null),
            "use initiative_key or clear_initiative, not both");
        if (initiative)
            Require(request.Type is null && request.InitiativeKey is null && !request.ClearInitiative,
                "initiatives are Epics and have no type or parent initiative");
        if (action == "create") Require(request.Status is null, "new issues start in the workflow's initial status");
        if (action == "thread") Require(request.Summary is null && request.DescriptionMarkdown is null &&
            request.Labels is null && request.Priority is null && request.Type is null && request.Status is null &&
            request.InitiativeKey is null && !request.ClearInitiative, "thread accepts only key");
        if (action != "list") Require(request.Query is null && request.PageToken is null && !request.OpenOnly,
            "query, page_token and open_only are list options");
        else Require(request.Key is null && request.Summary is null && request.DescriptionMarkdown is null &&
            request.Labels is null && request.Priority is null && !request.ClearInitiative,
            "list accepts query, type, status, initiative_key, open_only, limit and page_token");
    }

    private async Task<JiraItem> CreateAsync(string project, bool initiative, WorkspaceRequest request, CancellationToken ct)
    {
        var types = await jira.GetCreateIssueTypesAsync(project, ct);
        var type = initiative ? EpicType(types) : WorkItemType(project, types, request.Type ?? DefaultWorkItemType);
        if (request.InitiativeKey is { } parentKey)
            await RequireInitiativeAsync(project, parentKey, ct);
        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = project },
            ["summary"] = request.Summary!.Trim(),
            ["issuetype"] = new JsonObject { ["id"] = type.Id }
        };
        if (!string.IsNullOrWhiteSpace(request.DescriptionMarkdown))
            fields["description"] = AdfMarkdown.ToAdf(request.DescriptionMarkdown);
        if (request.Labels is { Count: > 0 } labels)
            fields["labels"] = new JsonArray(labels.Select(label => (JsonNode)label).ToArray());
        if (request.Priority is { } priority) fields["priority"] = new JsonObject { ["name"] = priority };
        if (request.InitiativeKey is { } parent) fields["parent"] = new JsonObject { ["key"] = parent };
        string key = await jira.CreateIssueAsync(fields, ct);
        return await GetAsync(project, initiative, key, ct);
    }

    private async Task<JiraItem> GetAsync(string project, bool initiative, string key, CancellationToken ct) =>
        ToItem(jira, await RequireIssueAsync(project, initiative, key, ct), full: true);

    private async Task<JiraItem> UpdateAsync(string project, bool initiative, WorkspaceRequest request, CancellationToken ct)
    {
        string key = request.Key!;
        var issue = await RequireIssueAsync(project, initiative, key, ct);
        var fields = new JsonObject();
        JsonObject? update = null;
        if (request.Summary is { } summary) fields["summary"] = summary.Trim();
        if (request.DescriptionMarkdown is { } description)
            fields["description"] = string.IsNullOrWhiteSpace(description) ? null : AdfMarkdown.ToAdf(description);
        if (request.Labels is { } labels)
            fields["labels"] = new JsonArray(labels.Select(label => (JsonNode)label).ToArray());
        if (request.Priority is { } priority) fields["priority"] = new JsonObject { ["name"] = priority };
        if (request.Type is { } typeName)
        {
            var type = WorkItemType(project, await jira.GetCreateIssueTypesAsync(project, ct), typeName);
            fields["issuetype"] = new JsonObject { ["id"] = type.Id };
        }
        if (request.InitiativeKey is { } parent)
        {
            await RequireInitiativeAsync(project, parent, ct);
            fields["parent"] = new JsonObject { ["key"] = parent };
        }
        else if (request.ClearInitiative)
            update = new JsonObject
            {
                ["parent"] = new JsonArray(new JsonObject { ["set"] = new JsonObject { ["none"] = true } })
            };

        // Resolve the transition before editing so an invalid status changes nothing.
        string? transitionId = null;
        if (request.Status is { } status && !status.Equals(StatusName(issue), StringComparison.OrdinalIgnoreCase))
        {
            var transitions = await jira.GetTransitionsAsync(key, ct);
            transitionId = transitions.FirstOrDefault(transition =>
                transition.ToStatus.Equals(status, StringComparison.OrdinalIgnoreCase))?.Id
                ?? throw new WorkspaceException("invalid_status", transitions.Count == 0
                    ? $"{key} has no available transitions from {StatusName(issue)}"
                    : $"{key} can move from {StatusName(issue)} to: " +
                      string.Join(", ", transitions.Select(t => t.ToStatus).Distinct(StringComparer.OrdinalIgnoreCase)));
        }

        if (fields.Count > 0 || update is not null) await jira.EditIssueAsync(key, fields, update, ct);
        if (transitionId is not null) await jira.TransitionAsync(key, transitionId, ct);
        return await GetAsync(project, initiative, key, ct);
    }

    private async Task<JiraPage> ListAsync(string project, bool initiative, WorkspaceRequest request, CancellationToken ct)
    {
        var epic = (await jira.GetCreateIssueTypesAsync(project, ct)).FirstOrDefault(type => type.IsEpic);
        var clauses = new List<string> { $"project = {Quote(project)}" };
        if (initiative)
            clauses.Add($"issuetype = {(epic ?? throw new WorkspaceException("jira_epic_type_unavailable", $"{project} has no Epic issue type")).Id}");
        else if (epic is not null)
            clauses.Add($"issuetype != {epic.Id}");
        if (request.Type is { } type) clauses.Add($"issuetype = {Quote(type)}");
        if (request.Status is { } status) clauses.Add($"status = {Quote(status)}");
        if (request.OpenOnly) clauses.Add("statusCategory != Done");
        if (request.InitiativeKey is { } parent) clauses.Add($"parent = {parent}");
        if (SearchText(request.Query) is { } text) clauses.Add($"summary ~ {Quote(text)}");
        string jql = string.Join(" AND ", clauses) + " ORDER BY created DESC";
        var page = await jira.SearchAsync(jql, request.Limit, request.PageToken, ct);
        return new JiraPage(page.Issues.Select(issue => ToItem(jira, issue, full: false)).ToList(), page.NextPageToken);
    }

    private async Task<JsonElement> RequireIssueAsync(string project, bool initiative, string key, CancellationToken ct)
    {
        if (!key.StartsWith(project + "-", StringComparison.Ordinal)) throw new WorkspaceException("item_not_found");
        var issue = await jira.GetIssueAsync(key, ct);
        var fields = issue.GetProperty("fields");
        // A moved issue keeps redirecting from its old key; it must still be in this project.
        if (!InProject(issue, project)) throw new WorkspaceException("item_not_found");
        bool epic = IsEpic(fields);
        if (initiative && !epic)
            throw new WorkspaceException("not_an_initiative", $"{key} is not an Epic; use the work_item tools");
        if (!initiative && epic)
            throw new WorkspaceException("is_an_initiative", $"{key} is an Epic; use the initiative tools");
        return issue;
    }

    private async Task RequireInitiativeAsync(string project, string key, CancellationToken ct)
    {
        try { await RequireIssueAsync(project, initiative: true, key, ct); }
        catch (WorkspaceException error) when (error.Code is "item_not_found" or "not_an_initiative")
        {
            throw new WorkspaceException("initiative_unavailable_in_project", $"{key} is not an Epic in {project}");
        }
    }

    private static JiraIssueType EpicType(IReadOnlyList<JiraIssueType> types) =>
        types.FirstOrDefault(type => type.IsEpic) ?? throw new WorkspaceException("jira_epic_type_unavailable");

    private static JiraIssueType WorkItemType(string project, IReadOnlyList<JiraIssueType> types, string name)
    {
        // Sub-tasks need a non-epic parent and Epics are initiatives, so neither is a work-item type.
        var valid = types.Where(type => !type.Subtask && !type.IsEpic).ToList();
        return valid.FirstOrDefault(type => type.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new WorkspaceException("invalid_issue_type",
                $"'{name}' is not available in {project}; valid types: " + string.Join(", ", valid.Select(t => t.Name)));
    }

    internal static bool InProject(JsonElement issue, string project) =>
        issue.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object &&
        fields.TryGetProperty("project", out var owner) && JiraClient.Text(owner, "key") == project;

    /// <summary>Maps a Jira REST issue (or a webhook's issue, which has the same shape) to the tool item.</summary>
    internal static JiraItem ToItem(JiraClient jira, JsonElement issue, bool full)
    {
        var fields = issue.GetProperty("fields");
        string key = JiraClient.Text(issue, "key") ?? "";
        JiraParent? parent = null;
        if (fields.TryGetProperty("parent", out var parentIssue) && parentIssue.ValueKind == JsonValueKind.Object &&
            JiraClient.Text(parentIssue, "key") is { } parentKey)
        {
            var parentFields = parentIssue.TryGetProperty("fields", out var pf) ? pf : default;
            parent = new JiraParent(parentKey, JiraClient.Text(parentFields, "summary"),
                parentFields.ValueKind == JsonValueKind.Object && parentFields.TryGetProperty("issuetype", out var pt)
                    ? JiraClient.Text(pt, "name") : null);
        }
        string? description = null;
        bool? truncated = null;
        if (full)
        {
            description = fields.TryGetProperty("description", out var adf) ? AdfMarkdown.ToMarkdown(adf) : "";
            truncated = description.Length > MaxDescription;
        }
        var status = fields.TryGetProperty("status", out var s) ? s : default;
        var category = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("statusCategory", out var c) ? c : default;
        return new JiraItem(
            Key: key,
            Summary: JiraClient.Text(fields, "summary") ?? "",
            Type: fields.TryGetProperty("issuetype", out var type) ? JiraClient.Text(type, "name") ?? "" : "",
            Status: JiraClient.Text(status, "name") ?? "",
            StatusCategory: JiraClient.Text(category, "name") ?? "",
            Labels: fields.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? labels.EnumerateArray().Select(label => label.GetString() ?? "").ToList() : [],
            Priority: fields.TryGetProperty("priority", out var priority) ? JiraClient.Text(priority, "name") : null,
            Parent: parent,
            Assignee: fields.TryGetProperty("assignee", out var assignee) ? JiraClient.Text(assignee, "displayName") : null,
            Created: JiraClient.Text(fields, "created"),
            Updated: JiraClient.Text(fields, "updated"),
            Url: jira.BrowseUrl(key),
            DescriptionMarkdown: truncated == true ? description![..MaxDescription] : description,
            UnabridgedDescription: truncated == true ? description : null,
            DescriptionTruncated: truncated,
            IsEpic: IsEpic(fields),
            JiraId: JiraClient.Text(issue, "id"));
    }

    internal static bool IsEpic(JsonElement fields)
    {
        if (!fields.TryGetProperty("issuetype", out var type)) return false;
        int level = type.TryGetProperty("hierarchyLevel", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 0;
        return new JiraIssueType("", JiraClient.Text(type, "name") ?? "", false, level).IsEpic;
    }

    private static string StatusName(JsonElement issue) =>
        issue.GetProperty("fields").TryGetProperty("status", out var status) ? JiraClient.Text(status, "name") ?? "" : "";

    /// <summary>JQL string literal.</summary>
    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// `summary ~` is Jira's word search, not a literal substring match. Search operators are
    /// replaced with spaces so agent text can never change the query's meaning.
    /// </summary>
    internal static string? SearchText(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string words = SearchOperatorRegex().Replace(query, " ").Trim();
        words = MultipleSpacesRegex().Replace(words, " ");
        return words.Length == 0 ? null : words;
    }

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]+-[1-9][0-9]*$")] internal static partial Regex IssueKeyRegex();
    [GeneratedRegex(@"[+\-&|!(){}\[\]^""~*?\\:/]")] private static partial Regex SearchOperatorRegex();
    [GeneratedRegex(@"\s+")] private static partial Regex MultipleSpacesRegex();
}
