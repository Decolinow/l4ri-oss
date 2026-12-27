namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>Which level of the resolution chain a search configuration came from.</summary>
public static class RagSearchConfigOrigin
{
    /// <summary>The search rule bound to the agent.</summary>
    public const string Agent = "agent";
    /// <summary>The settings of the collection.</summary>
    public const string Collection = "collection";
    /// <summary>The search rule marked as the default of the tenant.</summary>
    public const string TenantDefault = "tenant-default";
    /// <summary>The default derived from the modules the tenant has enabled.</summary>
    public const string ModuleDefault = "module-default";
}

/// <summary>The search settings in force for a collection, and for an agent when one was given.</summary>
/// <param name="HybridSearch">The configuration the search runs with.</param>
/// <param name="Origin">Where it came from (see <see cref="RagSearchConfigOrigin"/>).</param>
/// <param name="PolicyName">Name of the search rule, when the origin is one.</param>
/// <param name="HyDEAvailable">Whether this host can expand queries (HyDE); without it <see cref="HybridSearchConfig.HyDEEnabled"/> has no effect.</param>
public sealed record RagSearchSettings(
    HybridSearchConfig HybridSearch,
    string Origin,
    string? PolicyName,
    bool HyDEAvailable);

/// <summary>Where one source placed a result.</summary>
/// <param name="Source">The source: <c>vector</c>, <c>keyword</c> or <c>graph</c>.</param>
/// <param name="Rank">Position in that source's list, 1 for the first.</param>
/// <param name="Score">Score the source gave; the scale differs between sources.</param>
public sealed record RagResultSource(string Source, int Rank, double Score);

/// <summary>A search result with the reasons it ranked where it did.</summary>
/// <param name="Content">The chunk text.</param>
/// <param name="Score">Score of the last ranking step.</param>
/// <param name="Metadata">Metadata of the chunk.</param>
/// <param name="Sources">The sources that returned the chunk.</param>
/// <param name="VectorScore">Score of the vector source, when it returned the chunk.</param>
/// <param name="KeywordScore">Score of the keyword source, when it returned the chunk.</param>
/// <param name="GraphScore">Score of the graph source, when it returned the chunk.</param>
/// <param name="RerankScore">Score of the reranker, when it ordered the list.</param>
/// <param name="Section">Heading path of the chunk.</param>
/// <param name="Page">Source page or page range.</param>
public sealed record RagExplainedResult(
    string Content,
    double Score,
    IDictionary<string, object> Metadata,
    IReadOnlyList<RagResultSource> Sources,
    double? VectorScore,
    double? KeywordScore,
    double? GraphScore,
    double? RerankScore,
    string? Section,
    string? Page);

/// <summary>The results of an explained search, what the search did and the settings it ran with.</summary>
/// <param name="Results">The results, best first.</param>
/// <param name="Summary">What the search did.</param>
/// <param name="Settings">The settings it ran with.</param>
public sealed record RagExplainedOutcome(
    IReadOnlyList<RagExplainedResult> Results,
    RagSearchSummary Summary,
    RagSearchSettings Settings);

/// <summary>Narrows a search to some documents. Empty members narrow nothing.</summary>
/// <param name="Tags">Keeps documents that have at least one of these tags.</param>
/// <param name="DocumentTitle">Keeps the documents with this title.</param>
public sealed record RagDocumentFilter(IReadOnlyList<string>? Tags = null, string? DocumentTitle = null)
{
    /// <summary>Whether the filter narrows nothing.</summary>
    public bool IsEmpty => string.IsNullOrWhiteSpace(DocumentTitle) && Tags?.Any(tag => !string.IsNullOrWhiteSpace(tag)) != true;
}
