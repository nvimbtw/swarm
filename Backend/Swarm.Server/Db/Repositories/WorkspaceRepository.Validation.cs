using Swarm.Server.Workspace;

namespace Swarm.Server.Db.Repositories;

public sealed partial class WorkspaceRepository
{
    private static void Validate(string action, WorkspaceRequest request)
    {
        bool needsId = action is "get" or "update" or "delete";
        bool needsVersion = action is "update" or "delete";
        if ((needsId && request.Id is not > 0) || (needsVersion && request.ExpectedVersion is not > 0))
            throw new WorkspaceException("invalid_workspace_request");

        if (request.Limit is < 1 or > 20 || request.AfterId < 0 || request.Query?.Length > 200)
            throw new WorkspaceException("invalid_workspace_request");

        if (action == "create" && string.IsNullOrWhiteSpace(request.Title))
            throw new WorkspaceException("invalid_workspace_request");
        if (request.Title is not null && (string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 200))
            throw new WorkspaceException("invalid_workspace_request");
        if (request.Markdown?.Length > 8000)
            throw new WorkspaceException("invalid_workspace_request");
    }
}
