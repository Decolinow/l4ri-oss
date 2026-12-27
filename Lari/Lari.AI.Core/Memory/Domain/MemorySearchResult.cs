namespace Lari.AI.Core.Memory.Domain;

/// <summary>One memory found by a search, as a tier returned it and as the ranking left it.</summary>
/// <param name="Id">The memory id.</param>
/// <param name="Content">The memory text.</param>
/// <param name="Score">Relevance from 0 to 1. A tier reports its own retrieval score; after ranking it is the fused or boosted score, which is
/// only comparable within one result list.</param>
/// <param name="SessionId">The session the memory was saved in.</param>
/// <param name="Category">The category the memory was saved with.</param>
/// <param name="Importance">Importance on the scale 1 (minor) to 5 (critical).</param>
/// <param name="Reason">Why the memory was saved, as the saving agent wrote it.</param>
/// <param name="CreatedAt">When the memory was saved; null when the tier does not know it.</param>
/// <param name="ReferencedChunks">Document chunks the memory points at, when the tier resolves them; otherwise null.</param>
public sealed record MemorySearchResult(
    string Id,
    string Content,
    double Score,
    string SessionId,
    string Category,
    int Importance,
    string Reason,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<ReferencedChunk>? ReferencedChunks = null)
{
    /// <summary>The agent the memory is private to; null when every agent of the user may recall it. See <see cref="UserMemory.AgentScope"/>.</summary>
    public string? AgentScope { get; init; }
}

/// <summary>A document chunk that a memory refers to.</summary>
/// <param name="ChunkId">Id of the chunk in its collection.</param>
/// <param name="Content">The chunk text.</param>
/// <param name="DocumentId">Id of the document the chunk belongs to, when known.</param>
/// <param name="ChunkIndex">Position of the chunk in its document, when known.</param>
public sealed record ReferencedChunk(
    string ChunkId,
    string Content,
    string? DocumentId,
    int? ChunkIndex)
{
    /// <summary>
    /// Collection the chunk belongs to, when the tier knows it. The memory service hands a chunk to an agent only when this names a
    /// collection the agent may use.
    /// </summary>
    public Guid? CollectionId { get; init; }
}
