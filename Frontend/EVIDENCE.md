# Work page evidence ledger

| Claim shown in the UI | Source | Confidence | Allowed wording | Where shown |
| --- | --- | --- | --- | --- |
| Issue key, summary, type, status, assignee, updated date, and Jira URL belong to the issue | Configured Jira Cloud REST API, fetched by `JiraClient.SearchAsync` and mapped by `JiraTracker.ToItem` | High; the values are read live from Jira | Display the returned values as Jira data; do not infer Swarm ownership or status | Work table |
| A Swarm project maps to a Jira project | Persisted `Project.JiraProjectKey`, provisioned by server configuration or `/setup-project` | High; server-side project mapping | Show the mapped Jira project key | Work project heading and dashboard API |
| Project list entries are configured for this backend | `Project` rows with a non-null `JiraProjectKey` | High | Say “configured Jira projects”; do not imply this is every Jira project the credential can access | Project selector and empty state |

The API intentionally omits Jira credentials and descriptions. The endpoint is unauthenticated, so the no-login limitation is disclosed in `PRODUCT.md` and `Backend/docs/workspace.md`.
