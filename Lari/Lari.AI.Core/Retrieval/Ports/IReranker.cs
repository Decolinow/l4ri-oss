using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Reorders retrieved candidates by their relevance to the query.</summary>
public interface IReranker
{
    /// <summary>Name of the reranker.</summary>
    string Name { get; }

    /// <summary>Returns the candidates in the new order.</summary>
    Task<IReadOnlyList<RankedResult>> RerankAsync(
        string query,
        IReadOnlyList<RankedResult> candidates,
        CancellationToken cancellationToken = default);
}
