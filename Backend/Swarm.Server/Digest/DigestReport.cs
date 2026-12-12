namespace Swarm.Server.Digest;

public sealed record DigestProject(long Id, string Key, string Name, long ServerId, string GuildId);

/// <summary>An agent session: its name, owner (Discord ID and display name) and harness.</summary>
public sealed record DigestAgent(Guid SessionId, string Name, string Harness, string OwnerId, string? OwnerName);

/// <summary>
/// One request: <see cref="Kind"/> is agent.submit (from a person) or agent.delegate (from another agent).
/// <see cref="ChannelId"/> is the Discord channel or thread it came from, when known.
/// </summary>
public sealed record DigestRequest(Guid Id, Guid TargetSessionId, Guid? RequesterSessionId, string Kind,
    string Status, string Prompt, string? Model, string? ChannelId, string CreatedAt)
{
    public bool FromAgent => Kind == "agent.delegate";

    /// <summary>done, failed (failed, interrupted or lost) or open (still sending, queued or running).</summary>
    public string Outcome => Status switch
    {
        "completed" => "done",
        "failed" or "interrupted" or "unknown" or "rejected" => "failed",
        _ => "open"
    };
}

/// <summary>A Jira issue an agent session created or updated through the MCP tools.</summary>
public sealed record DigestTouch(Guid SessionId, string Key, string Summary, string? Url, string Action,
    string CreatedAt);

/// <summary>
/// What one agent did in the window: requests it received, agent-to-agent requests it sent (handoffs), and the
/// Jira issues it touched.
/// </summary>
public sealed record DigestSection(DigestAgent Agent, IReadOnlyList<DigestRequest> Received,
    IReadOnlyList<DigestRequest> Handoffs, IReadOnlyList<DigestTouch> Touches);

/// <summary>
/// One project's digest for <see cref="Date"/>, covering [<see cref="From"/>, <see cref="To"/>).
/// <see cref="Agents"/> names every session mentioned, including handoff targets in other projects.
/// </summary>
public sealed record DigestReport(DigestProject Project, DateOnly Date, DateTimeOffset From, DateTimeOffset To,
    IReadOnlyList<DigestSection> Sections, IReadOnlyDictionary<Guid, DigestAgent> Agents)
{
    public bool IsEmpty => Sections.Count == 0;
}
