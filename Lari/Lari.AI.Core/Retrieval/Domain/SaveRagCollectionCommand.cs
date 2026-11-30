namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Create/update payload for a RAG collection. <see cref="HybridSearch"/>,
/// <see cref="QueryLogEnabled"/>, <see cref="EmbeddingModuleName"/>, and
/// <see cref="EmbeddingModel"/> are optional so pre-R5.2 clients keep
/// working; on update a null value leaves the existing setting unchanged.
/// </summary>
public sealed record SaveRagCollectionCommand(
    string Name,
    string? Description,
    int? EmbeddingDimensions = null,
    bool IsEnabled = true,
    HybridSearchConfig? HybridSearch = null,
    bool? QueryLogEnabled = null,
    string? EmbeddingModuleName = null,
    string? EmbeddingModel = null);
