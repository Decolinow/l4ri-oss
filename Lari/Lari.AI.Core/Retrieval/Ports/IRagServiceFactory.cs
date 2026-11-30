namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Builds an <see cref="IRagService"/> bound to a specific
/// <see cref="IVectorStore"/> instance. Used together with
/// <see cref="IVectorStoreResolver"/> so <c>DefaultRagManagementService</c>
/// and <c>VectorMemoryBackend</c> can operate against the tenant's active
/// vector store instead of a single store fixed at startup.
/// </summary>
public interface IRagServiceFactory
{
    /// <summary>
    /// Creates a RAG service bound to the specified vector store.
    /// </summary>
    IRagService Create(IVectorStore vectorStore);

    /// <summary>
    /// Creates a RAG service bound to the specified vector store and tenant-resolved
    /// embedding generator. Falls back to the default generator if tenant context
    /// is not available.
    /// </summary>
    ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Like <see cref="CreateAsync(IVectorStore, string?, string?, CancellationToken)"/>, and the service records its embedding
    /// usage under <paramref name="purposes"/> instead of the RAG purposes (long-term memory passes
    /// <see cref="Lari.AI.Core.Billing.Domain.EmbeddingUsagePurposes.Memory"/>). A factory that does not record usage itself
    /// keeps the default, which ignores them.
    /// </summary>
    ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        Lari.AI.Core.Billing.Domain.EmbeddingUsagePurposes purposes,
        CancellationToken cancellationToken = default)
        => CreateAsync(vectorStore, tenantId, embeddingModuleName, cancellationToken);

    /// <summary>
    /// Like the overload with purposes, and every embedding request carries <paramref name="embeddingModelId"/> as its model id
    /// (<c>EmbeddingGenerationOptions.ModelId</c>) when it is set; null leaves the model to the module's own configuration. A factory that
    /// cannot pin a model ignores it.
    /// </summary>
    ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        Lari.AI.Core.Billing.Domain.EmbeddingUsagePurposes purposes,
        string? embeddingModelId,
        CancellationToken cancellationToken = default)
        => CreateAsync(vectorStore, tenantId, embeddingModuleName, purposes, cancellationToken);
}
