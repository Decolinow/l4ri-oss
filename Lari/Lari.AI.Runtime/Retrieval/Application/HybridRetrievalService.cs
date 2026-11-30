using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Combines the results of several retrieval strategies: fuses them and optionally reranks the fused list.
/// </summary>
public sealed class HybridRetrievalService
{
    private readonly IFusionStrategy _fusion;
    private readonly IReranker? _reranker;
    private readonly int _maxResults;
    private readonly ILogger? _logger;

    /// <summary>Creates the service; at most <paramref name="maxResults"/> results are returned.</summary>
    public HybridRetrievalService(
        IFusionStrategy fusion,
        IReranker? reranker = null,
        int maxResults = 5,
        ILogger? logger = null)
    {
        _fusion = fusion;
        _reranker = reranker;
        _maxResults = maxResults;
        _logger = logger;
    }

    /// <summary>
    /// Builds the service from a <see cref="HybridSearchConfig"/> via
    /// <see cref="IHybridRetrievalComponentFactory"/>;
    /// <c>MaxResults</c> caps the returned top-K.
    /// </summary>
    public static HybridRetrievalService FromConfig(
        HybridSearchConfig config,
        IHybridRetrievalComponentFactory componentFactory,
        ILogger? logger = null)
        => new(
            componentFactory.CreateFusion(config),
            componentFactory.CreateReranker(config),
            config.MaxResults,
            logger);

    /// <summary>
    /// Like <see cref="FromConfig"/>, but resolves the reranker for <paramref name="tenantId"/> (the chat client named by
    /// <c>RerankModelId</c> for that tenant).
    /// </summary>
    public static async ValueTask<HybridRetrievalService> FromConfigAsync(
        HybridSearchConfig config,
        IHybridRetrievalComponentFactory componentFactory,
        string tenantId,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
        => new(
            componentFactory.CreateFusion(config),
            await componentFactory.CreateRerankerAsync(config, tenantId, cancellationToken),
            config.MaxResults,
            logger);

    /// <summary>
    /// Fuses the results of the strategies, reranks them when a reranker is set, and returns at most <paramref name="topK"/> results.
    /// </summary>
    public async Task<IReadOnlyList<RankedResult>> RetrieveAsync(
        string query,
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(Math.Min(topK, _maxResults), 1, 100);
        var fused = _fusion.Fuse(resultsByStrategy, limit);

        if (_reranker != null && fused.Count > 1)
        {
            // Reranking is a best-effort stage: on a failure the fused order is kept.
            try
            {
                fused = await _reranker.RerankAsync(query, fused, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger?.LogWarning(
                    exception,
                    "Reranker {Reranker} failed; keeping the fused order.",
                    _reranker.Name);
            }
        }

        return fused.Take(limit).ToArray();
    }
}
