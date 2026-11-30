using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Ingests documents into a collection and searches them.</summary>
public interface IRagService
{
    /// <summary>Ingests the documents into the collection.</summary>
    Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default);
    /// <summary>Searches the collection and returns up to <paramref name="limit"/> results.</summary>
    Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken);
    /// <summary>
    /// Searches the collection, keeping only chunks whose metadata equals <paramref name="filter"/>.
    /// </summary>
    Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        IDictionary<string, object> filter,
        int limit,
        CancellationToken cancellationToken);
}
