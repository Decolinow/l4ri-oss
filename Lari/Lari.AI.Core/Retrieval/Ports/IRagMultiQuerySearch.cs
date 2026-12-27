using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// An <see cref="IRagService"/> that can search several texts in one request, as query expansion does: the texts are embedded together
/// and every list is scored against one lexical query. It is a separate port so existing <see cref="IRagService"/> implementations are
/// unchanged; a caller asks the service whether it implements this and otherwise searches the texts one by one.
/// </summary>
public interface IRagMultiQuerySearch
{
    /// <summary>
    /// Searches the collection once per text of <paramref name="queries"/> and returns one list per text, in the same order, each with up
    /// to <paramref name="limit"/> results. <paramref name="lexicalQuery"/> (the query as the user typed it) is what the lexical part of
    /// every score is matched against; <paramref name="filter"/> is a metadata equality filter (<c>null</c> for none).
    /// </summary>
    Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> SearchManyAsync(
        string collectionName,
        IReadOnlyList<string> queries,
        string lexicalQuery,
        IDictionary<string, object>? filter,
        int limit,
        CancellationToken cancellationToken);
}
