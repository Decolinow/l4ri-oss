using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Resolves the top-level agents visible to a requesting user.</summary>
public interface IAgentTopologyResolver
{
    /// <summary>
    /// Resolves the first-level agents the user may use, optionally on behalf of <paramref name="requestingAgentId"/>.
    /// </summary>
    ValueTask<AgentTopologySnapshot> ResolveAsync(
        string tenantId,
        string userId,
        AgentId? requestingAgentId = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Resolves and enforces an agent's configured RAG collections.</summary>
public interface IAgentKnowledgeBaseResolver
{
    /// <summary>Summarizes the knowledge bases the agent is configured with, limited to the tenant's.</summary>
    ValueTask<IReadOnlyList<KnowledgeBaseSummary>> ResolveSummariesAsync(
        AgentDefinition agent,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the agent may use the knowledge base named or identified by <paramref name="collectionNameOrId"/>.
    /// </summary>
    ValueTask<bool> CanAccessAsync(
        AgentDefinition agent,
        string collectionNameOrId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the agent may use the knowledge base with the given id.</summary>
    ValueTask<bool> CanAccessCollectionAsync(
        AgentDefinition agent,
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
