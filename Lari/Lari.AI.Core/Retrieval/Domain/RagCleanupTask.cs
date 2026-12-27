namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>What a <see cref="RagCleanupTask"/> asks the cleanup pass to do.</summary>
public enum RagCleanupTaskKind
{
    /// <summary>
    /// The catalog row of the collection is gone or going: remove the vector collection, the keyword entries and
    /// the graph documents of the collection.
    /// </summary>
    CollectionDelete,

    /// <summary>
    /// A vector collection may have been created for this collection id: remove it unless a catalog row with this
    /// collection id exists.
    /// </summary>
    CollectionProvision
}

/// <summary>The chunk ids of one document of a collection that is being deleted (keyword and graph cleanup).</summary>
public sealed record RagCleanupDocument(Guid DocumentId, IReadOnlyList<string> ChunkIds)
{
    /// <summary>Revision of the kept original file to delete; null when the document has none.</summary>
    public string? SourceRevision { get; init; }
}

/// <summary>
/// Durable work record for backend cleanup that spans systems without a transaction (catalog, vector store, keyword
/// backend, graph store). It is written before the risky step and removed after success; the reconciler drains
/// leftovers. Stored by value in MongoDB and Redis.
/// </summary>
public sealed record RagCleanupTask
{
    /// <summary>Identifier of the task.</summary>
    public required Guid Id { get; init; }
    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>What the cleanup pass has to do.</summary>
    public required RagCleanupTaskKind Kind { get; init; }
    /// <summary>The collection the cleanup is about.</summary>
    public required Guid CollectionId { get; init; }
    /// <summary>Name of the vector store that holds (or may hold) the collection. Empty by default.</summary>
    public string VectorStoreName { get; init; } = string.Empty;
    /// <summary>Name of the embedding module the collection was created with; <c>null</c> when unknown.</summary>
    public string? EmbeddingModuleName { get; init; }

    /// <summary>Document ids and chunk ids for keyword and graph cleanup; set for <see cref="RagCleanupTaskKind.CollectionDelete"/>.</summary>
    public IReadOnlyList<RagCleanupDocument> DocumentChunks { get; init; } = [];

    /// <summary>How many times the cleanup has been attempted.</summary>
    public int Attempts { get; init; }
    /// <summary>The error of the last failed attempt; <c>null</c> when there was none.</summary>
    public string? LastError { get; init; }
    /// <summary>When the task was written (UTC).</summary>
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>When the task was last updated (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
