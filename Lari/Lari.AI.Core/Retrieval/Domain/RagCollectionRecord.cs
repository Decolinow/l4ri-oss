namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Persisted RAG collection. Stored by value in Mongo/Redis; missing fields in
/// previously stored documents resolve to the initializer defaults below
/// (<c>HybridConfig</c> null, <c>QueryLogEnabled</c> true) so existing
/// collections keep recording the query log until configured otherwise.
/// </summary>
public sealed record RagCollectionRecord
{
    /// <summary>Identifier of the collection.</summary>
    public required Guid Id { get; init; }
    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>Collection name, as agents and tools refer to it.</summary>
    public required string Name { get; init; }
    /// <summary>Description of what the collection holds. Empty by default.</summary>
    public string Description { get; init; } = string.Empty;
    /// <summary>Name of the vector store that holds the collection's vectors.</summary>
    public required string VectorStoreName { get; init; }
    /// <summary>
    /// Dimension of the embedding vectors. Default 1536; fixed once documents exist (see <see cref="EmbeddingDimensionMismatchException"/>).
    /// </summary>
    public int EmbeddingDimensions { get; init; } = 1536;
    /// <summary>Whether the collection is searchable. Default <c>true</c>.</summary>
    public bool IsEnabled { get; init; } = true;
    /// <summary>When the collection was created (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>When the collection was last updated (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Optional per-collection retrieval configuration. When set it overrides
    /// the module-derived defaults; an agent-bound <c>RagPolicy</c> overrides
    /// this.
    /// </summary>
    public HybridSearchConfig? HybridConfig { get; init; }

    /// <summary>
    /// Whether searches against this collection are recorded in the query log.
    /// Defaults to true to preserve pre-configuration behavior.
    /// </summary>
    public bool QueryLogEnabled { get; init; } = true;

    /// <summary>
    /// Optional pinned embedding provider module (e.g. "openrouter"). When set,
    /// ingest and search resolve embeddings through this module; a disabled
    /// module raises <see cref="Lari.AI.Core.Modules.Domain.ModuleNotEnabledException"/>
    /// (translated to 403 at the API boundary). When unset, the explicit host
    /// default generator is used.
    /// </summary>
    public string? EmbeddingModuleName { get; init; }

    /// <summary>
    /// Optional model id used by <see cref="EmbeddingModuleName"/>. When unset,
    /// the module's declared default (or its configured <c>Model</c>) is used.
    /// </summary>
    public string? EmbeddingModel { get; init; }
}
