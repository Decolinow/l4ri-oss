using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>The optional parts of a vector query a search configuration can turn on.</summary>
internal readonly record struct VectorQueryOptions(bool HypotheticalAsDocument, bool LexicalIncludesContent)
{
    public bool Any => HypotheticalAsDocument || LexicalIncludesContent;
}

/// <summary>A vector search that honours <see cref="VectorQueryOptions"/>; the first query is the one the user typed.</summary>
internal interface ITunedVectorSearch
{
    Task<IReadOnlyList<IReadOnlyList<RagQueryResult>>> SearchTunedAsync(
        string collectionName,
        IReadOnlyList<string> queries,
        IDictionary<string, object>? filter,
        int limit,
        VectorQueryOptions options,
        CancellationToken cancellationToken);
}
