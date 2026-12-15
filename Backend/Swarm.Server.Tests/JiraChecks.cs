using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Swarm.Server.Connections;
using Swarm.Server.Db;
using Swarm.Server.Db.Repositories;
using Swarm.Server.Jira;
using Swarm.Server.Workspace;

/// <summary>Jira tracker checks against FakeJira only. No live Jira site is contacted.</summary>
static class JiraChecks
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static async Task<WorkspaceException> Reject(string code, Func<Task> operation)
    {
        try { await operation(); }
        catch (WorkspaceException error) when (error.Code == code) { return error; }
        throw new Exception("Expected rejection: " + code);
    }

    public static async Task RunAsync()
    {
        MarkdownConversion();
        await ClientErrorsAsync();
        await TrackerAsync();
        Console.WriteLine("Jira client, ADF conversion and initiative/work-item tool mapping checks passed.");
    }

    private static void MarkdownConversion()
    {
        const string markdown = """
            # Goal

            Ship **search** with *filters*, `code`, ~~old~~ and [docs](https://example.com/a).
            Second line joins the paragraph.

            - first
            - second
              - nested
            1. one
            2. two

            ```csharp
            var x = 1;
            ```

            > quoted text

            ---
            """;
        var adf = AdfMarkdown.ToAdf(markdown);
        var content = adf["content"]!.AsArray();
        string[] types = content.Select(node => node!["type"]!.GetValue<string>()).ToArray();
        Check(adf["type"]!.GetValue<string>() == "doc" && adf["version"]!.GetValue<int>() == 1, "ADF root is a version 1 doc");
        Check(types.SequenceEqual(["heading", "paragraph", "bulletList", "orderedList", "codeBlock", "blockquote", "rule"]),
            "Markdown blocks map to ADF nodes: " + string.Join(",", types));
        Check(content[0]!["attrs"]!["level"]!.GetValue<int>() == 1, "Heading level is kept");
        var inline = content[1]!["content"]!.AsArray();
        Check(inline.Any(n => n!["text"]!.GetValue<string>() == "search" && n["marks"]![0]!["type"]!.GetValue<string>() == "strong"),
            "Bold becomes a strong mark");
        Check(inline.Any(n => n!["text"]!.GetValue<string>() == "docs" &&
            n["marks"]![0]!["attrs"]!["href"]!.GetValue<string>() == "https://example.com/a"), "Links keep their href");
        Check(inline.Any(n => n!["marks"]?[0]?["type"]?.GetValue<string>() == "code"), "Inline code becomes a code mark");
        var nested = content[2]!["content"]![1]!["content"]![1]!;
        Check(nested["type"]!.GetValue<string>() == "bulletList", "Indented list items nest inside their parent item");
        Check(content[4]!["attrs"]!["language"]!.GetValue<string>() == "csharp" &&
            content[4]!["content"]![0]!["text"]!.GetValue<string>() == "var x = 1;", "Code blocks keep language and text");

        string back = AdfMarkdown.ToMarkdown(JsonSerializer.SerializeToElement(adf));
        string expected = """
            # Goal

            Ship **search** with *filters*, `code`, ~~old~~ and [docs](https://example.com/a). Second line joins the paragraph.

            - first
            - second
              - nested

            1. one
            2. two

            ```csharp
            var x = 1;
            ```

            > quoted text

            ---
            """.ReplaceLineEndings("\n");
        Check(back == expected, "ADF converts back to equivalent Markdown:\n" + back);
        Check(AdfMarkdown.ToMarkdown(JsonSerializer.SerializeToElement(AdfMarkdown.ToAdf(back))) == expected,
            "Markdown → ADF → Markdown is stable");

        // Jira-authored nodes that have no Markdown equivalent degrade to readable text.
        var jiraAuthored = JsonDocument.Parse("""
            {"type":"doc","version":1,"content":[
              {"type":"paragraph","content":[
                {"type":"mention","attrs":{"id":"5b10","text":"@Mia Krystof"}},
                {"type":"text","text":" please check "},
                {"type":"inlineCard","attrs":{"url":"https://example.com/pr/1"}},
                {"type":"hardBreak"},
                {"type":"emoji","attrs":{"shortName":":tada:","text":"🎉"}}]},
              {"type":"table","content":[
                {"type":"tableRow","content":[
                  {"type":"tableHeader","content":[{"type":"paragraph","content":[{"type":"text","text":"Size"}]}]},
                  {"type":"tableHeader","content":[{"type":"paragraph","content":[{"type":"text","text":"Area"}]}]}]}]},
              {"type":"panel","attrs":{"panelType":"info"},"content":[{"type":"paragraph","content":[{"type":"text","text":"Note"}]}]},
              {"type":"mediaSingle","content":[{"type":"media","attrs":{"id":"x","type":"file"}}]}]}
            """).RootElement;
        string rendered = AdfMarkdown.ToMarkdown(jiraAuthored);
        Check(rendered == "@Mia Krystof please check https://example.com/pr/1  \n🎉\n\n| Size | Area |\n\n> Note\n\n[attachment]",
            "Unsupported ADF nodes degrade to readable Markdown:\n" + rendered);
        Check(AdfMarkdown.ToMarkdown(default) == "", "A missing description is empty Markdown");

        var hardBreak = AdfMarkdown.ToAdf("line one  \nline two")["content"]![0]!["content"]!.AsArray();
        Check(hardBreak.Count == 3 && hardBreak[1]!["type"]!.GetValue<string>() == "hardBreak", "Two trailing spaces are a hard break");
        var literal = AdfMarkdown.ToAdf(@"snake_case_name and 2 * 3 and \*not italic\*")["content"]![0]!["content"]!.AsArray();
        Check(literal.Count == 1 && literal[0]!["marks"] is null &&
            literal[0]!["text"]!.GetValue<string>() == "snake_case_name and 2 * 3 and *not italic*",
            "Intra-word underscores, lone asterisks and escapes stay literal");
    }

    private static async Task ClientErrorsAsync()
    {
        var unconfigured = new JiraClient(new HttpClient(new FakeJira()), new JiraOptions(null, null, null));
        Check(!unconfigured.IsConfigured, "Missing JIRA_* settings leave the client unconfigured");
        await Reject("jira_not_configured", () => unconfigured.GetIssueAsync("SWARM-1", default));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JIRA_BASE_URL"] = "https://site.atlassian.net", ["JIRA_EMAIL"] = "a@b.c", ["JIRA_API_TOKEN"] = "t"
        }).Build();
        Check(JiraOptions.From(configuration).IsConfigured, "JIRA_* environment variables configure the client");

        var fake = new FakeJira();
        var client = fake.Client();
        var notFound = await Reject("item_not_found", () => client.GetIssueAsync("SWARM-404", default));
        Check(notFound.Message.Contains("Issue does not exist"), "404 keeps Jira's message as detail");
        await Reject("jira_project_not_found", () => client.GetCreateIssueTypesAsync("NOPE", default));

        var wrongToken = new JiraClient(new HttpClient(fake), FakeJira.Options with { ApiToken = "wrong" });
        var unauthorized = await Reject("jira_unauthorized", () => wrongToken.GetIssueAsync("SWARM-1", default));
        Check(!unauthorized.Message.Contains("wrong"), "Errors never echo the API token");

        fake.Override = _ => FakeJira.Error(HttpStatusCode.Forbidden, ["You do not have permission to create issues in this project."]);
        var forbidden = await Reject("jira_forbidden", () => client.CreateIssueAsync(new JsonObject(), default));
        Check(forbidden.Message.Contains("permission"), "403 reports Jira's reason");
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        await Reject("jira_rate_limited", () => client.GetIssueAsync("SWARM-1", default));
        fake.Override = _ => FakeJira.Plain(HttpStatusCode.BadGateway, "<html>bad gateway</html>");
        await Reject("jira_unavailable", () => client.GetIssueAsync("SWARM-1", default));
        fake.Override = _ => throw new HttpRequestException("connection refused");
        await Reject("jira_unavailable", () => client.GetIssueAsync("SWARM-1", default));
        fake.Override = null;

        var badRequest = await Reject("jira_rejected_request", () => client.CreateIssueAsync(new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = "SWARM" }, ["summary"] = "",
            ["issuetype"] = new JsonObject { ["id"] = "10001" }
        }, default));
        Check(badRequest.Message.Contains("summary: You must specify a summary"), "400 field errors are reported");
    }

    private static async Task TrackerAsync()
    {
        using var fixture = new TestDatabase();
        var database = fixture.Database;
        await new CreateDatabase(database).InitializeAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1",
            ["Workspace:Projects:0:JiraProjectKey"] = "swarm",
            ["Workspace:Projects:0:MemberDiscordIds:0"] = "owner",
            ["Workspace:Projects:1:Key"] = "unmapped", ["Workspace:Projects:1:GuildId"] = "1"
        }).Build();
        var provisioning = new ProjectProvisioning(database);
        await provisioning.ApplyAsync(configuration);
        await provisioning.ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1"
        }).Build());
        Check(await Scalar(database, "SELECT COUNT(*) FROM Project WHERE Key='alpha' AND JiraProjectKey='SWARM';") == 1,
            "Provisioning stores the upper-case Jira key and keeps it when the setting is omitted later");
        bool invalidKeyRejected = false;
        try
        {
            await provisioning.ApplyAsync(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workspace:Projects:0:Key"] = "alpha", ["Workspace:Projects:0:GuildId"] = "1",
                ["Workspace:Projects:0:JiraProjectKey"] = "not a key"
            }).Build());
        }
        catch (InvalidOperationException) { invalidKeyRejected = true; }
        Check(invalidKeyRejected, "Invalid Jira project keys are configuration errors");

        var registry = new SessionRegistry(new SessionRepository(database));
        var connection = Guid.NewGuid();
        var session = Guid.NewGuid();
        var unmappedSession = Guid.NewGuid();
        var outsider = Guid.NewGuid();
        await registry.RegisterAsync(connection, new("owner", "machine", "Laptop"), new(session, "Agent", "alpha", "codex", "solo"));
        await registry.RegisterAsync(connection, new("owner", "machine", "Laptop"), new(unmappedSession, "Agent", "unmapped", "codex", "solo"));
        await registry.RegisterAsync(connection, new("outsider", "machine", "Laptop"), new(outsider, "Other", "alpha", "codex", "solo"));
        var fake = new FakeJira();
        var service = new WorkspaceService(registry, new WorkspaceRepository(database), new JiraTracker(database, fake.Client()));
        var unconfiguredService = new WorkspaceService(registry, new WorkspaceRepository(database),
            new JiraTracker(database, new JiraClient(new HttpClient(fake), new JiraOptions(null, null, null))));

        async Task<JsonElement> Call(string entity, string action, WorkspaceRequest request, WorkspaceService? using_ = null) =>
            JsonSerializer.SerializeToElement(await (using_ ?? service).ExecuteAsync(connection,
                $"workspace.{entity}.{action}", request, default), JsonOptions);
        int Sent(string method, string pathStart) =>
            fake.Requests.Count(r => r.Method == method && r.Path.StartsWith(pathStart, StringComparison.Ordinal));

        await Reject("project_unavailable_or_not_allowed", () => Call("initiative", "list", new(outsider)));
        await Reject("jira_not_configured", () => Call("initiative", "list", new(session), unconfiguredService));
        await Reject("jira_project_not_configured", () => Call("work_item", "list", new(unmappedSession)));
        Check(fake.Requests.IsEmpty, "Authorization and configuration fail before any Jira request");
        await Reject("unknown_workspace_operation", () => Call("initiative", "delete", new(session, Key: "SWARM-1")));
        await Reject("unknown_workspace_operation", () => Call("work_item", "delete", new(session, Key: "SWARM-1")));
        await Reject("invalid_workspace_request", () => Call("work_item", "get", new(session, Id: 1)));
        await Reject("invalid_workspace_request", () => Call("work_item", "get", new(session, Key: "swarm-1")));
        await Reject("invalid_workspace_request", () => Call("work_item", "create", new(session, Summary: "x", Labels: ["has space"])));
        await Reject("invalid_workspace_request", () => Call("initiative", "create", new(session, Summary: "x", Type: "Bug")));

        // Initiatives are Epics.
        var epic = (await Call("initiative", "create", new(session, Summary: "Agent collaboration",
            DescriptionMarkdown: "## Scope\n\n- search\n- filters", Labels: ["area:agents"]))).GetProperty("item");
        string epicKey = epic.GetProperty("key").GetString()!;
        var createBody = JsonNode.Parse(fake.Requests.Last(r => r.Method == "POST" && r.Path == "/rest/api/3/issue").Body!)!;
        Check(epicKey == "SWARM-1" && createBody["fields"]!["issuetype"]!["id"]!.GetValue<string>() == "10000" &&
            createBody["fields"]!["project"]!["key"]!.GetValue<string>() == "SWARM", "Initiatives are created as Epics in the mapped project");
        Check(createBody["fields"]!["description"]!["content"]![0]!["type"]!.GetValue<string>() == "heading",
            "Descriptions are sent as ADF");
        Check(epic.GetProperty("type").GetString() == "Epic" && epic.GetProperty("isEpic").GetBoolean() &&
            epic.GetProperty("status").GetString() == "To Do" &&
            epic.GetProperty("statusCategory").GetString() == "To Do" &&
            epic.GetProperty("descriptionMarkdown").GetString() == "## Scope\n\n- search\n- filters" &&
            epic.GetProperty("url").GetString() == "https://fake-site.atlassian.net/browse/SWARM-1" &&
            epic.GetProperty("labels")[0].GetString() == "area:agents", "Initiative reads include status, Markdown description and URL");
        Check(!epic.TryGetProperty("version", out _), "Jira-backed items have no version");

        // Work items default to Task; types are case-insensitive project types.
        var task = (await Call("work_item", "create", new(session, Summary: "Search features",
            InitiativeKey: epicKey, Labels: ["size:s", "kind:feature"]))).GetProperty("item");
        Check(task.GetProperty("type").GetString() == "Task" && !task.GetProperty("isEpic").GetBoolean() &&
            task.GetProperty("parent").GetProperty("key").GetString() == epicKey &&
            task.GetProperty("parent").GetProperty("summary").GetString() == "Agent collaboration" &&
            task.GetProperty("labels").GetArrayLength() == 2 && task.GetProperty("priority").GetString() == "Medium" &&
            task.GetProperty("assignee").GetString() == "Mia Krystof", "Work items default to Task, under their epic, with labels");
        var bug = (await Call("work_item", "create", new(session, Summary: "Fix filters", Type: "bug", Priority: "High")))
            .GetProperty("item");
        Check(bug.GetProperty("type").GetString() == "Bug" && bug.GetProperty("priority").GetString() == "High" &&
            bug.GetProperty("parent").ValueKind == JsonValueKind.Null && bug.GetProperty("assignee").ValueKind == JsonValueKind.Null,
            "Standalone work items accept the project's types and priority names");
        var invalidType = await Reject("invalid_issue_type", () => Call("work_item", "create", new(session, Summary: "x", Type: "Feature")));
        Check(invalidType.Message.EndsWith("valid types: Task, Bug, Story"), "Invalid types list valid ones: " + invalidType.Message);
        await Reject("invalid_issue_type", () => Call("work_item", "create", new(session, Summary: "x", Type: "Epic")));
        var badPriority = await Reject("jira_rejected_request", () => Call("work_item", "create",
            new(session, Summary: "x", Priority: "Urgent")));
        Check(badPriority.Message.Contains("priority"), "Jira field errors reach the agent");
        await Reject("initiative_unavailable_in_project", () => Call("work_item", "create",
            new(session, Summary: "x", InitiativeKey: bug.GetProperty("key").GetString())));
        await Reject("initiative_unavailable_in_project", () => Call("work_item", "create",
            new(session, Summary: "x", InitiativeKey: "SWARM-999")));
        Check(fake.IssueCount == 3, "Rejected creates make no issues");

        // Entity kinds and project scoping.
        string taskKey = task.GetProperty("key").GetString()!, bugKey = bug.GetProperty("key").GetString()!;
        await Reject("is_an_initiative", () => Call("work_item", "get", new(session, Key: epicKey)));
        await Reject("not_an_initiative", () => Call("initiative", "get", new(session, Key: taskKey)));
        int before = fake.Requests.Count;
        await Reject("item_not_found", () => Call("work_item", "get", new(session, Key: "OTHER-2")));
        Check(fake.Requests.Count == before, "Keys of other Jira projects are rejected locally");
        await Reject("item_not_found", () => Call("work_item", "get", new(session, Key: "SWARM-404")));

        // Lists use JQL in the project with nextPageToken paging.
        var children = await Call("work_item", "list", new(session, InitiativeKey: epicKey));
        Check(children.GetProperty("items").GetArrayLength() == 1 &&
            children.GetProperty("items")[0].GetProperty("key").GetString() == taskKey &&
            children.GetProperty("items")[0].GetProperty("descriptionMarkdown").ValueKind == JsonValueKind.Null,
            "Work-item lists filter by epic and omit descriptions");
        var firstPage = await Call("work_item", "list", new(session, Limit: 1));
        string token = firstPage.GetProperty("nextPageToken").GetString()!;
        var secondPage = await Call("work_item", "list", new(session, Limit: 1, PageToken: token));
        Check(firstPage.GetProperty("items")[0].GetProperty("key").GetString() == bugKey &&
            secondPage.GetProperty("items")[0].GetProperty("key").GetString() == taskKey &&
            secondPage.GetProperty("nextPageToken").ValueKind == JsonValueKind.Null, "Paging follows nextPageToken, newest first");
        var searchRequest = JsonNode.Parse(fake.Requests.Last(r => r.Path == "/rest/api/3/search/jql").Body!)!;
        Check(searchRequest["jql"]!.GetValue<string>() == "project = \"SWARM\" AND issuetype != 10000 ORDER BY created DESC" &&
            searchRequest["nextPageToken"]!.GetValue<string>() == token && searchRequest["maxResults"]!.GetValue<int>() == 1,
            "Work-item JQL is project-scoped and excludes epics");
        var epics = await Call("initiative", "list", new(session, Query: "collaboration"));
        Check(epics.GetProperty("items").GetArrayLength() == 1 && epics.GetProperty("items")[0].GetProperty("key").GetString() == epicKey,
            "Initiative lists only contain epics and search summaries");
        await Call("work_item", "list", new(session, Query: "fix \"filters\" OR project = X*", Type: "Bug", Status: "To Do", OpenOnly: true));
        string jql = JsonNode.Parse(fake.Requests.Last(r => r.Path == "/rest/api/3/search/jql").Body!)!["jql"]!.GetValue<string>();
        Check(jql == "project = \"SWARM\" AND issuetype != 10000 AND issuetype = \"Bug\" AND status = \"To Do\" " +
            "AND statusCategory != Done AND summary ~ \"fix filters OR project = X\" ORDER BY created DESC",
            "Filters are quoted and search text cannot inject JQL: " + jql);

        // Status changes use the workflow's transitions, matched by target status.
        int putsBefore = Sent("PUT", "/rest/api/3/issue/");
        var invalidStatus = await Reject("invalid_status", () => Call("work_item", "update",
            new(session, Key: taskKey, Summary: "Renamed", Status: "verification")));
        Check(invalidStatus.Message.EndsWith("can move from To Do to: In Progress, In Review, Done") &&
            Sent("PUT", "/rest/api/3/issue/") == putsBefore, "Invalid statuses list targets and change nothing: " + invalidStatus.Message);
        var moved = (await Call("work_item", "update", new(session, Key: taskKey, Status: "in progress",
            Summary: "Search features v2", DescriptionMarkdown: "Use **JQL**", Labels: ["size:m"]))).GetProperty("item");
        var transition = JsonNode.Parse(fake.Requests.Last(r => r.Path.EndsWith("/transitions") && r.Method == "POST").Body!)!;
        Check(transition["transition"]!["id"]!.GetValue<string>() == "21" && moved.GetProperty("status").GetString() == "In Progress" &&
            moved.GetProperty("statusCategory").GetString() == "In Progress" && moved.GetProperty("summary").GetString() == "Search features v2" &&
            moved.GetProperty("descriptionMarkdown").GetString() == "Use **JQL**" && moved.GetProperty("labels").GetArrayLength() == 1,
            "Updates edit fields and transition by target status name");
        int transitionsBefore = Sent("POST", $"/rest/api/3/issue/{taskKey}/transitions");
        await Call("work_item", "update", new(session, Key: taskKey, Status: "IN PROGRESS"));
        Check(Sent("POST", $"/rest/api/3/issue/{taskKey}/transitions") == transitionsBefore, "The current status needs no transition");

        var unlinked = (await Call("work_item", "update", new(session, Key: taskKey, ClearInitiative: true))).GetProperty("item");
        var clearBody = JsonNode.Parse(fake.Requests.Last(r => r.Method == "PUT").Body!)!;
        Check(unlinked.GetProperty("parent").ValueKind == JsonValueKind.Null &&
            clearBody["update"]!["parent"]![0]!["set"]!["none"]!.GetValue<bool>(), "clear_initiative removes the parent epic");
        var linked = (await Call("work_item", "update", new(session, Key: bugKey, InitiativeKey: epicKey, Type: "Story", DescriptionMarkdown: "")))
            .GetProperty("item");
        var linkBody = JsonNode.Parse(fake.Requests.Last(r => r.Method == "PUT").Body!)!;
        Check(linked.GetProperty("parent").GetProperty("key").GetString() == epicKey && linked.GetProperty("type").GetString() == "Story" &&
            linkBody["fields"]!.AsObject().ContainsKey("description") && linkBody["fields"]!["description"] is null &&
            linked.GetProperty("descriptionMarkdown").GetString() == "", "Linking sets the epic parent; empty Markdown clears the description");
        var closedEpic = (await Call("initiative", "update", new(session, Key: epicKey, Status: "Done"))).GetProperty("item");
        Check(closedEpic.GetProperty("statusCategory").GetString() == "Done", "Initiatives use the workflow too");
        Check((await Call("initiative", "list", new(session, OpenOnly: true))).GetProperty("items").GetArrayLength() == 0,
            "open_only hides done items");

        // Long human-written descriptions are truncated to fit the socket frame.
        var longKey = (await Call("work_item", "create", new(session, Summary: "Long", DescriptionMarkdown: new string('a', 8000))))
            .GetProperty("item").GetProperty("key").GetString()!;
        Check((await Call("work_item", "get", new(session, Key: longKey))).GetProperty("item").GetProperty("descriptionTruncated").GetBoolean() == false,
            "An 8000 character description fits");

        Check(await Scalar(database, "SELECT COUNT(*) FROM sqlite_master WHERE name IN " +
            "('Initiative','WorkItem','WorkItemEvent','WorkItemLink','WorkItemOverview');") == 0,
            "The legacy tracker tables no longer exist");
        Check(fake.Requests.All(r => !r.Path.Contains("/rest/api/3/issue/") || r.Method != "DELETE"), "Jira issues are never deleted");
    }

    private static async Task<long> Scalar(DatabaseService database, string sql)
    {
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
