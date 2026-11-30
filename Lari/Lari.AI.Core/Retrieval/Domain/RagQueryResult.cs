namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A search hit.
/// </summary>
/// <param name="Content">The chunk text.</param>
/// <param name="Score">Relevance score; larger is better.</param>
/// <param name="Metadata">Metadata of the chunk (see <see cref="RagMetadataKeys"/>).</param>
public record RagQueryResult(
    string Content,
    double Score,
    IDictionary<string, object> Metadata);
