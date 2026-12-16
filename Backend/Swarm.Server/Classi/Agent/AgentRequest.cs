namespace Swarm.Server.Classi;

public sealed record AgentRequest(
    Guid SessionId,
    string Prompt,
    string Delivery = "queue",
    string? Model = null,
    string? Reasoning = null,
    AgentRequester? Requester = null,
    // "answer" for an ask-and-wait answer from a person (QuestionId names the question); null for ordinary prompts.
    string? Kind = null,
    long? QuestionId = null
);

/// <summary>
/// Set when another agent session, not a person in Discord, sent the request. Kind is "delegate" for an
/// agent-to-agent request and "result" when Swarm returns a finished delegated request to its requester.
/// </summary>
public sealed record AgentRequester(Guid SessionId, string Name, Guid? ParentRequestId, string Kind = "delegate");
