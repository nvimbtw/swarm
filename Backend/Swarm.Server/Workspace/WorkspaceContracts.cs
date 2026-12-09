using Swarm.Server.Connections;
using Swarm.Server.Classi;

namespace Swarm.Server.Workspace;

/// <summary>The message is the stable code, optionally followed by ": detail" for the agent.</summary>
public sealed class WorkspaceException(string code, string? detail = null)
    : Exception(string.IsNullOrWhiteSpace(detail) ? code : $"{code}: {detail}")
{
    public string Code { get; } = code;
}

/// <summary>
/// One wire shape for every workspace tool. Documents use the numeric <see cref="Id"/>,
/// <see cref="Title"/>, <see cref="Markdown"/>, <see cref="ExpectedVersion"/> and <see cref="AfterId"/>.
/// Jira-backed initiatives and work items use <see cref="Key"/>, <see cref="Summary"/>,
/// <see cref="DescriptionMarkdown"/>, labels, Jira status/type/priority names and <see cref="PageToken"/>.
/// </summary>
public sealed record WorkspaceRequest(Guid SessionId, long? Id = null, string? Title = null,
    string? Markdown = null, int? ExpectedVersion = null, string? Query = null, int Limit = 20, long AfterId = 0,
    string? Key = null, string? Summary = null, string? DescriptionMarkdown = null, string? Type = null,
    string? Status = null, string? Priority = null, IReadOnlyList<string>? Labels = null,
    string? InitiativeKey = null, bool ClearInitiative = false, bool OpenOnly = false, string? PageToken = null);

public sealed record WorkspaceItem(long Id, long ProjectId, string Title, int Version,
    string CreatedAt, string UpdatedAt, string? Markdown = null);
public sealed record WorkspacePage(IReadOnlyList<WorkspaceItem> Items, long Total, long? NextAfterId);

/// <summary>Versioned project documents, stored in SQLite and published to Discord.</summary>
public interface IWorkspaceRepository
{
    Task<object> ExecuteAsync(RegisteredSession session, string kind, WorkspaceRequest request, CancellationToken ct);
}

/// <summary>Initiatives (epics) and work items, stored in the project's Jira.</summary>
public interface IIssueTracker
{
    Task<object> ExecuteAsync(RegisteredSession session, string entity, string action, WorkspaceRequest request,
        CancellationToken ct);
}

public interface IWorkspaceDiscordPublisher
{
    Task AfterDocumentWriteAsync(long projectId, string action, long documentId, string title, CancellationToken ct);
    Task PublishPendingDocumentsAsync(long projectId, CancellationToken ct);
}

public sealed class WorkspaceService(SessionRegistry sessions, IWorkspaceRepository repository, IIssueTracker tracker)
{
    public Task<object> ExecuteAsync(Guid connectionId, string kind, WorkspaceRequest request, CancellationToken ct)
    {
        var parts = kind.Split('.');
        bool document = parts is ["workspace", "document", "create" or "get" or "update" or "delete" or "list"];
        // Jira deletes are permanent, so there are no initiative/work-item delete operations.
        bool tracked = parts is ["workspace", "initiative" or "work_item", "create" or "get" or "update" or "list" or "thread"];
        if (!document && !tracked) throw new WorkspaceException("unknown_workspace_operation");
        var session = sessions.FindConnected(connectionId, request.SessionId)
            ?? throw new WorkspaceException("session_unavailable_or_not_allowed");
        return document
            ? repository.ExecuteAsync(session, kind, request, ct)
            : tracker.ExecuteAsync(session, parts[1], parts[2], request, ct);
    }
}
