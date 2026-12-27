using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Resolves the effective RAG configuration for a collection:
/// agent-bound <see cref="RagPolicy"/> &gt; collection-level
/// <see cref="HybridSearchConfig"/> &gt; tenant default <see cref="RagPolicy"/> &gt; module-derived default. Query-log
/// enablement follows the same chain.
/// </summary>
public interface IRagSearchConfigResolver
{
    /// <summary>
    /// Returns the search configuration in force for the collection, and for the agent when given.
    /// </summary>
    ValueTask<EffectiveRagSearchConfig> ResolveAsync(
        Guid collectionId,
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default);
}
