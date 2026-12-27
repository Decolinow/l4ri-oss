using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Maps the names stored on an agent definition to enabled tenant RAG collections and enforces the same mapping at tool
/// execution time. Every agent, the built-in orchestrator included, may use only the collections listed on it.
/// </summary>
public sealed class DefaultAgentKnowledgeBaseResolver(IRagCatalogStore? catalog = null)
    : IAgentKnowledgeBaseResolver
{
    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<KnowledgeBaseSummary>> ResolveSummariesAsync(
        AgentDefinition agent,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (catalog is null || agent.KnowledgeBases.Count == 0)
        {
            return Array.Empty<KnowledgeBaseSummary>();
        }

        var collections = await catalog.ListCollectionsAsync(tenantId, cancellationToken);
        return collections
            .Where(collection => collection.IsEnabled && IsConfigured(agent, collection))
            .OrderBy(collection => collection.Name, StringComparer.OrdinalIgnoreCase)
            .Select(collection => new KnowledgeBaseSummary(
                collection.Name,
                collection.Description))
            .DistinctBy(summary => summary.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanAccessAsync(
        AgentDefinition agent,
        string collectionNameOrId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (catalog is null || string.IsNullOrWhiteSpace(collectionNameOrId))
        {
            return false;
        }

        var collections = await catalog.ListCollectionsAsync(tenantId, cancellationToken);
        var collection = TryResolveCollection(collections, collectionNameOrId);
        return collection is not null
            && collection.IsEnabled
            && IsConfigured(agent, collection);
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanAccessCollectionAsync(
        AgentDefinition agent,
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (catalog is null || collectionId == Guid.Empty)
        {
            return false;
        }

        var collection = await catalog.GetCollectionAsync(
            collectionId,
            tenantId,
            cancellationToken);
        return collection is not null
            && collection.IsEnabled
            && IsConfigured(agent, collection);
    }

    private static RagCollectionRecord? TryResolveCollection(
        IReadOnlyList<RagCollectionRecord> collections,
        string value)
    {
        if (Guid.TryParse(value, out var id))
        {
            return collections.FirstOrDefault(collection => collection.Id == id);
        }

        return collections.FirstOrDefault(collection =>
            collection.Name.Equals(value, StringComparison.OrdinalIgnoreCase)
            || collection.VectorStoreName.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether an entry of <see cref="AgentDefinition.KnowledgeBases"/> refers to the collection: by id, name or vector store
    /// name, ignoring case.
    /// </summary>
    public static bool Refers(string configured, RagCollectionRecord collection)
        => configured.Equals(collection.Id.ToString(), StringComparison.OrdinalIgnoreCase)
        || configured.Equals(collection.Name, StringComparison.OrdinalIgnoreCase)
        || configured.Equals(collection.VectorStoreName, StringComparison.OrdinalIgnoreCase);

    private static bool IsConfigured(
        AgentDefinition agent,
        RagCollectionRecord collection)
        => agent.KnowledgeBases.Any(configured => Refers(configured, collection));
}
