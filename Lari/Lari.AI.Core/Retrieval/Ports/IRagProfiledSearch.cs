using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>How a RAG search scores the vector hits it returns.</summary>
public enum RagScoreProfile
{
    /// <summary>The collection score: 0.75 similarity, 0.15 document importance, 0.10 lexical match on title, description and tags.</summary>
    Collection = 0,

    /// <summary>
    /// Similarity and lexical match only (the weights 0.75 and 0.10 renormalised to 1), with no document importance. Long-term
    /// memory searches with it: the importance of a memory is applied once, by the ranking strategy, not inside the vector score.
    /// </summary>
    SemanticOnly = 1
}

/// <summary>
/// An <see cref="IRagService"/> that can score a search another way than the collection default. It is a separate port so existing
/// <see cref="IRagService"/> implementations and callers are unchanged; a caller that wants a profile asks the service whether it
/// implements this and otherwise uses the plain search.
/// </summary>
public interface IRagProfiledSearch
{
    /// <summary>
    /// Searches the collection and scores the results with <paramref name="profile"/>; <paramref name="filter"/> is a metadata equality filter (<c>null</c> for none).
    /// </summary>
    Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        IDictionary<string, object>? filter,
        int limit,
        RagScoreProfile profile,
        CancellationToken cancellationToken);
}
