using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Distribution.Retrieval.Contracts;

/// <summary>
/// Wire payload for the <c>"retrieval"</c> capability's <c>"search"</c>
/// operation. Reuses Core domain types directly (no separate DTOs) —
/// System.Text.Json already round-trips them; <see cref="Filter"/>/result
/// metadata values come back as boxed <c>JsonElement</c>s rather than their
/// original CLR type after crossing the wire, a known trade-off of the wire format.
/// </summary>
public sealed record RetrievalSearchRequestPayload(
    int SchemaVersion,
    string CollectionName,
    string Query,
    int Limit,
    IDictionary<string, object>? Filter,
    string? EmbeddingModuleName = null,
    string? EmbeddingModel = null);

/// <summary>Wire payload of the response to the <c>search</c> operation.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
/// <param name="Results">The matches the worker found.</param>
/// <param name="Usage">The embedding calls the worker made, for the control plane to record.</param>
public sealed record RetrievalSearchResponsePayload(
    int SchemaVersion,
    IReadOnlyList<RagQueryResult> Results,
    IReadOnlyList<RetrievalUsage>? Usage = null);
