using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Swarm.Server.Jira;

/// <summary>
/// In-memory Jira Cloud (REST v3) for tests: never talks to a real site. It answers the endpoints
/// JiraClient uses with payloads shaped like Jira's, understands the JQL JiraTracker generates, and
/// records every request so checks can inspect what would have been sent.
/// </summary>
sealed class FakeJira : HttpMessageHandler
{
    public const string BaseUrl = "https://fake-site.atlassian.net";
    public const string Email = "bot@example.com";
    public const string Token = "fake-api-token";
    public const string Project = "SWARM";

    public static JiraOptions Options => new(BaseUrl, Email, Token);
    public JiraClient Client() => new(new HttpClient(this), Options);

    public ConcurrentQueue<(string Method, string Path, string? Body)> Requests { get; } = new();
    /// <summary>Return a response to short-circuit a request (used for 401/5xx scenarios).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
    /// <summary>Clock used to evaluate relative JQL dates such as <c>updated &lt;= -30d</c>.</summary>
    public DateTimeOffset Now { get; set; } = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);

    private readonly object gate = new();
    private readonly Dictionary<string, JsonObject> issues = new();
    private int nextNumber = 1;
    private int nextId = 10100;

    private static readonly (string Id, string Name, bool Subtask, int Level)[] IssueTypes =
    [
        ("10001", "Task", false, 0), ("10002", "Bug", false, 0), ("10003", "Story", false, 0),
        ("10000", "Epic", false, 1), ("10004", "Subtask", true, -1)
    ];
    private static readonly (string Id, string Name, string CategoryKey, string CategoryName, int CategoryId)[] Statuses =
    [
        ("10010", "To Do", "new", "To Do", 2), ("10011", "In Progress", "indeterminate", "In Progress", 4),
        ("10012", "In Review", "indeterminate", "In Progress", 4), ("10013", "Done", "done", "Done", 3)
    ];
    // Transition names deliberately differ from target status names.
    private static readonly Dictionary<string, (string Id, string Name)> TransitionsTo = new()
    {
        ["To Do"] = ("11", "Reopen"), ["In Progress"] = ("21", "Start work"),
        ["In Review"] = ("31", "Request review"), ["Done"] = ("41", "Resolve")
    };
    private static readonly string[] Priorities = ["Highest", "High", "Medium", "Low", "Lowest"];

    public int IssueCount { get { lock (gate) return issues.Count; } }

    /// <summary>Simulates a person deleting the issue directly in Jira.</summary>
    public bool Delete(string key) { lock (gate) return issues.Remove(key); }

    /// <summary>Adds an issue with chosen type, status and last-updated time for cleanup/search checks.</summary>
    public string SeedIssue(string summary, string status = "To Do", DateTimeOffset? updated = null,
        string type = "Task", string? parent = null)
    {
        lock (gate)
        {
            string key = $"{Project}-{nextNumber++}";
            string id = (nextId++).ToString();
            string typeId = IssueTypes.Single(t => t.Name.Equals(type, StringComparison.OrdinalIgnoreCase)).Id;
            string timestamp = (updated ?? Now).ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) + "+0000";
            issues[key] = new JsonObject
            {
                ["id"] = id, ["key"] = key, ["typeId"] = typeId, ["status"] = status,
                ["summary"] = summary, ["description"] = null, ["labels"] = new JsonArray(),
                ["priority"] = "Medium", ["parent"] = parent, ["created"] = timestamp, ["updated"] = timestamp
            };
            return key;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        string path = request.RequestUri!.AbsolutePath.TrimStart('/');
        Requests.Enqueue((request.Method.Method, request.RequestUri.PathAndQuery, body));
        if (Override?.Invoke(request) is { } overridden) return overridden;

        string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Email}:{Token}"));
        if (request.Headers.Authorization?.ToString() != expected || request.RequestUri.Host != new Uri(BaseUrl).Host)
            return Plain(HttpStatusCode.Unauthorized, "Client must be authenticated to access this resource.");

        lock (gate)
        {
            JsonObject? json = body is null ? null : JsonNode.Parse(body)!.AsObject();
            Match match;
            if (request.Method == HttpMethod.Get &&
                (match = Regex.Match(path, @"^rest/api/3/issue/createmeta/([^/]+)/issuetypes$")).Success)
                return match.Groups[1].Value == Project ? Json(HttpStatusCode.OK, CreateMeta())
                    : Error(HttpStatusCode.NotFound, [$"No project could be found with key '{match.Groups[1].Value}'."]);
            if (request.Method == HttpMethod.Post && path == "rest/api/3/issue") return Create(json!);
            if (request.Method == HttpMethod.Post && path == "rest/api/3/search/jql") return Search(json!);
            if ((match = Regex.Match(path, @"^rest/api/3/issue/([^/]+)(/transitions)?$")).Success)
            {
                string key = match.Groups[1].Value;
                // Jira accepts an issue id wherever it accepts a key (webhooks refetch by id).
                if (!issues.TryGetValue(key, out var issue) &&
                    (issue = issues.Values.FirstOrDefault(i => i["id"]!.GetValue<string>() == key)) is null)
                    return Error(HttpStatusCode.NotFound, ["Issue does not exist or you do not have permission to see it."]);
                bool transitions = match.Groups[2].Success;
                if (request.Method == HttpMethod.Get && !transitions) return Json(HttpStatusCode.OK, Render(issue));
                if (request.Method == HttpMethod.Put && !transitions) return Edit(issue, json!);
                if (request.Method == HttpMethod.Delete && !transitions)
                {
                    issues.Remove(issue["key"]!.GetValue<string>());
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
                if (request.Method == HttpMethod.Get) return Json(HttpStatusCode.OK, ListTransitions(issue));
                if (request.Method == HttpMethod.Post) return Transition(issue, json!);
            }
        }
        return Error(HttpStatusCode.NotFound, ["Unknown fake endpoint " + path]);
    }

    private static JsonObject CreateMeta() => new()
    {
        ["maxResults"] = 100, ["startAt"] = 0, ["total"] = IssueTypes.Length,
        ["issueTypes"] = new JsonArray(IssueTypes.Select(type => (JsonNode)IssueType(type.Id)).ToArray())
    };

    private static JsonObject IssueType(string id)
    {
        var type = IssueTypes.Single(t => t.Id == id);
        return new JsonObject
        {
            ["self"] = $"{BaseUrl}/rest/api/3/issuetype/{type.Id}", ["id"] = type.Id,
            ["description"] = $"A {type.Name.ToLowerInvariant()}.", ["iconUrl"] = $"{BaseUrl}/icon/{type.Id}",
            ["name"] = type.Name, ["untranslatedName"] = type.Name, ["subtask"] = type.Subtask,
            ["hierarchyLevel"] = type.Level
        };
    }

    private static JsonObject Status(string name)
    {
        var status = Statuses.Single(s => s.Name == name);
        return new JsonObject
        {
            ["self"] = $"{BaseUrl}/rest/api/3/status/{status.Id}", ["description"] = "", ["iconUrl"] = BaseUrl + "/",
            ["name"] = status.Name, ["id"] = status.Id,
            ["statusCategory"] = new JsonObject
            {
                ["self"] = $"{BaseUrl}/rest/api/3/statuscategory/{status.CategoryId}", ["id"] = status.CategoryId,
                ["key"] = status.CategoryKey, ["colorName"] = "blue-gray", ["name"] = status.CategoryName
            }
        };
    }

    private HttpResponseMessage Create(JsonObject request)
    {
        var fields = request["fields"]!.AsObject();
        var errors = new JsonObject();
        if (fields["project"]?["key"]?.GetValue<string>() != Project) errors["project"] = "valid project is required";
        if (string.IsNullOrWhiteSpace(fields["summary"]?.GetValue<string>()))
            errors["summary"] = "You must specify a summary of the issue.";
        string? typeId = fields["issuetype"]?["id"]?.GetValue<string>();
        if (IssueTypes.All(t => t.Id != typeId)) errors["issuetype"] = "Specify a valid issue type";
        ValidateCommon(fields, errors);
        if (errors.Count > 0) return Json(HttpStatusCode.BadRequest, new JsonObject { ["errorMessages"] = new JsonArray(), ["errors"] = errors });

        string key = $"{Project}-{nextNumber++}";
        string id = (nextId++).ToString();
        var stored = new JsonObject
        {
            ["id"] = id, ["key"] = key, ["typeId"] = typeId, ["status"] = "To Do",
            ["summary"] = fields["summary"]!.GetValue<string>(), ["description"] = fields["description"]?.DeepClone(),
            ["labels"] = fields["labels"]?.DeepClone() ?? new JsonArray(),
            ["priority"] = fields["priority"]?["name"]?.GetValue<string>() ?? "Medium",
            ["parent"] = fields["parent"]?["key"]?.GetValue<string>(),
            ["created"] = Timestamp(nextNumber), ["updated"] = Timestamp(nextNumber)
        };
        issues[key] = stored;
        return Json(HttpStatusCode.Created, new JsonObject
        {
            ["id"] = id, ["key"] = key, ["self"] = $"{BaseUrl}/rest/api/3/issue/{id}"
        });
    }

    private void ValidateCommon(JsonObject fields, JsonObject errors)
    {
        if (fields["priority"]?["name"]?.GetValue<string>() is { } priority && !Priorities.Contains(priority))
            errors["priority"] = $"Priority name '{priority}' is not valid";
        if (fields["labels"] is JsonArray labels && labels.Any(label => label!.GetValue<string>().Contains(' ')))
            errors["labels"] = "The label 'contains space' contains spaces which is invalid.";
        if (fields["parent"]?["key"]?.GetValue<string>() is { } parent &&
            (!issues.TryGetValue(parent, out var parentIssue) || parentIssue["typeId"]!.GetValue<string>() != "10000"))
            errors["parent"] = "Could not find issue by id or key.";
    }

    private static string Timestamp(int offset) =>
        new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(1)).AddMinutes(offset)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff") + "+0100";

    private HttpResponseMessage Edit(JsonObject issue, JsonObject request)
    {
        var fields = request["fields"]?.AsObject() ?? new JsonObject();
        var errors = new JsonObject();
        ValidateCommon(fields, errors);
        if (fields.ContainsKey("summary") && string.IsNullOrWhiteSpace(fields["summary"]?.GetValue<string>()))
            errors["summary"] = "You must specify a summary of the issue.";
        if (errors.Count > 0) return Json(HttpStatusCode.BadRequest, new JsonObject { ["errorMessages"] = new JsonArray(), ["errors"] = errors });
        foreach (var (name, value) in fields)
        {
            switch (name)
            {
                case "summary": issue["summary"] = value!.GetValue<string>(); break;
                case "description": issue["description"] = value?.DeepClone(); break;
                case "labels": issue["labels"] = value!.DeepClone(); break;
                case "priority": issue["priority"] = value!["name"]!.GetValue<string>(); break;
                case "issuetype": issue["typeId"] = value!["id"]!.GetValue<string>(); break;
                case "parent": issue["parent"] = value?["key"]?.GetValue<string>(); break;
                default:
                    return Json(HttpStatusCode.BadRequest, new JsonObject
                    {
                        ["errorMessages"] = new JsonArray(),
                        ["errors"] = new JsonObject { [name] = $"Field '{name}' cannot be set. It is not on the appropriate screen, or unknown." }
                    });
            }
        }
        if (request["update"]?["parent"] is JsonArray operations &&
            operations.Any(op => op?["set"]?["none"]?.GetValue<bool>() == true))
            issue["parent"] = null;
        issue["updated"] = Timestamp(nextNumber++ + 100);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private JsonObject ListTransitions(JsonObject issue)
    {
        string current = issue["status"]!.GetValue<string>();
        return new JsonObject
        {
            ["expand"] = "transitions",
            ["transitions"] = new JsonArray(TransitionsTo.Where(t => t.Key != current).Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Value.Id, ["name"] = t.Value.Name, ["to"] = Status(t.Key), ["hasScreen"] = false,
                ["isGlobal"] = true, ["isInitial"] = false, ["isAvailable"] = true, ["isConditional"] = false,
                ["isLooped"] = false
            }).ToArray())
        };
    }

    private HttpResponseMessage Transition(JsonObject issue, JsonObject request)
    {
        string? id = request["transition"]?["id"]?.GetValue<string>();
        var target = TransitionsTo.FirstOrDefault(t => t.Value.Id == id);
        if (target.Key is null || target.Key == issue["status"]!.GetValue<string>())
            return Error(HttpStatusCode.BadRequest, [$"Transition id '{id}' is not valid for this issue."]);
        issue["status"] = target.Key;
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private JsonObject Render(JsonObject issue, bool includeDescription = true)
    {
        string key = issue["key"]!.GetValue<string>();
        var fields = new JsonObject
        {
            ["summary"] = issue["summary"]!.GetValue<string>(),
            ["issuetype"] = IssueType(issue["typeId"]!.GetValue<string>()),
            ["status"] = Status(issue["status"]!.GetValue<string>()),
            ["labels"] = issue["labels"]!.DeepClone(),
            ["priority"] = new JsonObject
            {
                ["self"] = $"{BaseUrl}/rest/api/3/priority/3", ["iconUrl"] = BaseUrl + "/p.svg",
                ["name"] = issue["priority"]!.GetValue<string>(), ["id"] = "3"
            },
            ["assignee"] = key.EndsWith("-2") ? new JsonObject
            {
                ["self"] = $"{BaseUrl}/rest/api/3/user?accountId=5b10a2844c20165700ede21g",
                ["accountId"] = "5b10a2844c20165700ede21g", ["displayName"] = "Mia Krystof", ["active"] = true
            } : null,
            ["created"] = issue["created"]!.GetValue<string>(),
            ["updated"] = issue["updated"]!.GetValue<string>(),
            ["project"] = new JsonObject
            {
                ["self"] = $"{BaseUrl}/rest/api/3/project/10000", ["id"] = "10000", ["key"] = Project,
                ["name"] = "Swarm", ["projectTypeKey"] = "software", ["simplified"] = true
            }
        };
        if (includeDescription) fields["description"] = issue["description"]?.DeepClone();
        if (issue["parent"]?.GetValue<string>() is { } parentKey && issues.TryGetValue(parentKey, out var parent))
            fields["parent"] = new JsonObject
            {
                ["id"] = parent["id"]!.GetValue<string>(), ["key"] = parentKey,
                ["self"] = $"{BaseUrl}/rest/api/3/issue/{parent["id"]}",
                ["fields"] = new JsonObject
                {
                    ["summary"] = parent["summary"]!.GetValue<string>(),
                    ["status"] = Status(parent["status"]!.GetValue<string>()),
                    ["issuetype"] = IssueType(parent["typeId"]!.GetValue<string>())
                }
            };
        return new JsonObject
        {
            ["expand"] = "renderedFields,names,schema,operations,editmeta,changelog,versionedRepresentations",
            ["id"] = issue["id"]!.GetValue<string>(), ["self"] = $"{BaseUrl}/rest/api/3/issue/{issue["id"]}",
            ["key"] = key, ["fields"] = fields
        };
    }

    private HttpResponseMessage Search(JsonObject request)
    {
        string jql = request["jql"]!.GetValue<string>();
        int limit = request["maxResults"]?.GetValue<int>() ?? 50;
        int offset = request["nextPageToken"]?.GetValue<string>() is { } token
            ? int.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(token))) : 0;
        string where = jql.Split(" ORDER BY ")[0];
        var matches = issues.Values.Where(issue => where.Split(" AND ").All(clause => Matches(issue, clause.Trim())))
            .OrderByDescending(issue => int.Parse(issue["id"]!.GetValue<string>())).ToList();
        var page = matches.Skip(offset).Take(limit).ToList();
        bool last = offset + page.Count >= matches.Count;
        var response = new JsonObject
        {
            ["issues"] = new JsonArray(page.Select(issue => (JsonNode)Render(issue, includeDescription: false)).ToArray()),
            ["isLast"] = last
        };
        if (!last) response["nextPageToken"] = Convert.ToBase64String(Encoding.UTF8.GetBytes((offset + page.Count).ToString()));
        return Json(HttpStatusCode.OK, response);
    }

    private bool Matches(JsonObject issue, string clause)
    {
        static string Unquote(string value) => value.Trim().Trim('"').Replace("\\\"", "\"").Replace("\\\\", "\\");
        string typeId = issue["typeId"]!.GetValue<string>();
        string typeName = IssueTypes.Single(t => t.Id == typeId).Name;
        Match m;
        if ((m = Regex.Match(clause, "^project = (.+)$")).Success) return Unquote(m.Groups[1].Value) == Project;
        if ((m = Regex.Match(clause, @"^project in \((.+)\)$")).Success)
            return m.Groups[1].Value.Split(',').Select(part => Unquote(part.Trim()))
                .Contains(Project, StringComparer.OrdinalIgnoreCase);
        if ((m = Regex.Match(clause, "^issuetype (!?=) (.+)$")).Success)
        {
            string value = Unquote(m.Groups[2].Value);
            bool equal = value == typeId || value.Equals(typeName, StringComparison.OrdinalIgnoreCase);
            return m.Groups[1].Value == "=" ? equal : !equal;
        }
        if ((m = Regex.Match(clause, "^status = (.+)$")).Success)
            return Unquote(m.Groups[1].Value).Equals(issue["status"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        if (clause == "statusCategory != Done") return issue["status"]!.GetValue<string>() != "Done";
        if (clause == "statusCategory = Done") return issue["status"]!.GetValue<string>() == "Done";
        if ((m = Regex.Match(clause, @"^updated <= -(\d+)d$")).Success)
            return DateTimeOffset.TryParse(issue["updated"]!.GetValue<string>(), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var updated) && updated <= Now.AddDays(-int.Parse(m.Groups[1].Value));
        if ((m = Regex.Match(clause, "^parent = (.+)$")).Success) return issue["parent"]?.GetValue<string>() == m.Groups[1].Value;
        if ((m = Regex.Match(clause, "^summary ~ (.+)$")).Success)
            return Unquote(m.Groups[1].Value).Split(' ').All(word =>
                issue["summary"]!.GetValue<string>().Contains(word, StringComparison.OrdinalIgnoreCase));
        throw new InvalidOperationException("Fake Jira cannot evaluate JQL clause: " + clause);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };

    public static HttpResponseMessage Error(HttpStatusCode status, string[] messages) => Json(status, new JsonObject
    {
        ["errorMessages"] = new JsonArray(messages.Select(m => (JsonNode)m).ToArray()), ["errors"] = new JsonObject()
    });

    public static HttpResponseMessage Plain(HttpStatusCode status, string text) => new(status)
    {
        Content = new StringContent(text, Encoding.UTF8, "text/plain")
    };
}
