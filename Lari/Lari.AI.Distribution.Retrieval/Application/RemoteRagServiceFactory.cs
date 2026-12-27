using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Control-plane side <see cref="IRagServiceFactory"/>: builds a
/// tenant-bound <see cref="RemoteRagService"/> instead of a
/// <c>DefaultRagService</c>. The <see cref="IVectorStore"/> parameter every
/// <see cref="IRagServiceFactory"/> method takes is intentionally unused
/// here — the resolved worker owns its own vector store connection
/// (a shared query-serving index, not
/// a system of record); the control plane never needs one for a remote
/// capability.
/// </summary>
public sealed class RemoteRagServiceFactory(
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient,
    IEmbeddingUsageTracker? usageTracker = null) : IRagServiceFactory
{
    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>, because a remote service needs a tenant id; use <see cref="CreateAsync(IVectorStore, string?, string?, CancellationToken)"/>.</remarks>
    public IRagService Create(IVectorStore vectorStore)
        => throw new NotSupportedException(
            "Remote retrieval requires a tenant context to resolve a distribution binding — use CreateAsync.");

    /// <inheritdoc/>
    /// <remarks>Returns a <see cref="RemoteRagService"/> bound to <paramref name="tenantId"/> that sends <paramref name="embeddingModuleName"/> with every call; the vector store is not used. Throws <see cref="NotSupportedException"/> when <paramref name="tenantId"/> is null or blank.</remarks>
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName = null,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(CreateService(tenantId, embeddingModuleName, null, null));

    /// <inheritdoc/>
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes purposes,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(CreateService(tenantId, embeddingModuleName, null, purposes));

    /// <inheritdoc/>
    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes purposes,
        string? embeddingModelId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(CreateService(tenantId, embeddingModuleName, embeddingModelId, purposes));

    private IRagService CreateService(
        string? tenantId, string? embeddingModuleName, string? embeddingModel, EmbeddingUsagePurposes? purposes)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new NotSupportedException(
                "Remote retrieval requires a non-empty tenant id to resolve a distribution binding.");
        }

        return new RemoteRagService(
            tenantId, tenantBindingStore, targetCatalog, claimSigner, invocationClient,
            usageTracker, embeddingModuleName, embeddingModel, purposes);
    }
}
