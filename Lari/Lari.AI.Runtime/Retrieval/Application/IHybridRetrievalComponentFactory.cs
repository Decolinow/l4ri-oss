using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Maps a <see cref="HybridSearchConfig"/> onto the shared retrieval
/// primitives it controls: the <see cref="IFusionStrategy"/>
/// (RRF/WeightedLinear with the configured weights) and the optional
/// <see cref="IReranker"/>.
/// </summary>
public interface IHybridRetrievalComponentFactory
{
    /// <summary>Creates the fusion strategy of the configuration.</summary>
    IFusionStrategy CreateFusion(HybridSearchConfig config);

    /// <summary>
    /// Returns <c>null</c> when reranking is disabled, the kind is
    /// <see cref="RerankerKind.None"/>, or the requested kind has no
    /// available backing (a chat model reranker without an injected
    /// <c>IChatClient</c>) — the caller then skips reranking.
    /// </summary>
    IReranker? CreateReranker(HybridSearchConfig config);

    /// <summary>
    /// Tenant-aware variant used by the search path: a chat-model reranker resolves the client named by
    /// <see cref="HybridSearchConfig.RerankModelId"/> for <paramref name="tenantId"/>. The default implementation calls
    /// <see cref="CreateReranker"/>, so existing implementations keep working. Returns <c>null</c> when the configured
    /// model is unavailable (reranking is best-effort and the fused order is kept).
    /// </summary>
    ValueTask<IReranker?> CreateRerankerAsync(
        HybridSearchConfig config,
        string tenantId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(CreateReranker(config));
}
