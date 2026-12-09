namespace Swarm.Server.Classi;

/// <summary>Live project membership seen from a Swarm session: the project's name and whether the caller is an active member.</summary>
public sealed record SwarmProjectAccess(string ProjectName, bool CallerIsMember);

public enum SessionAccessResult
{
    Allowed,
    /// <summary>Not connected, not controllable, or a Solo session of another user (existence is not revealed).</summary>
    Unavailable,
    /// <summary>Swarm session whose project is not set up for its owner: owner only.</summary>
    ProjectNotSetUp,
    /// <summary>Swarm session of a set-up project, but the caller is not an active member.</summary>
    NotProjectMember
}

public sealed record SessionAccess(SessionAccessResult Result, RegisteredSession? Session = null,
    string? ProjectName = null)
{
    public bool Allowed => Result == SessionAccessResult.Allowed;

    /// <summary>Stable machine-readable code for routers and connectors.</summary>
    public string Code => Result switch
    {
        SessionAccessResult.Allowed => "allowed",
        SessionAccessResult.ProjectNotSetUp => "swarm_project_not_set_up_owner_only",
        SessionAccessResult.NotProjectMember => "swarm_project_member_required",
        _ => "session_unavailable_or_not_allowed"
    };

    /// <summary>Human explanation for the Discord user who was refused.</summary>
    public string Explanation => Result switch
    {
        SessionAccessResult.Allowed => "Allowed.",
        SessionAccessResult.ProjectNotSetUp =>
            $"`{Clean(Session!.Name)}` is in Swarm mode, but its project `{Clean(Session.ProjectId)}` isn't set up " +
            "on this Swarm server, so only the session's owner can send prompts.",
        SessionAccessResult.NotProjectMember =>
            $"`{Clean(Session!.Name)}` is in Swarm mode for project **{Clean(ProjectName ?? Session.ProjectId)}**; " +
            "only active members of that project can send prompts, and you're not one. Ask a project admin to add you.",
        _ => "That session isn't connected, doesn't accept Discord prompts, or isn't available to you. " +
             "Choose one of the sessions offered by autocomplete."
    };

    private static string Clean(string value) => value.Replace("`", "'").Replace("*", "");
}
