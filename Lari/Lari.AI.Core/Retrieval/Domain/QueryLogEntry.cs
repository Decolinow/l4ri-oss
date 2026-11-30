namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// One chunk a RAG search returned.
/// <see cref="ChunkId"/> is the deterministic graph chunk id
/// <c>{documentId}-{chunkIndex}</c> used by <c>:Chunk</c> nodes, not the
/// vector-store record id; <see cref="Position"/> is the result's 0-based rank
/// and <see cref="Score"/> the final score the query log should remember for
/// implicit feedback. <see cref="ChunkId"/> is null when the result carried no
/// resolvable document/chunk metadata (no <c>[:RETURNED]</c> edge is created).
/// </summary>
public sealed record QueryLogResult(
    string? ChunkId,
    int Position,
    double Score);

/// <summary>
/// A recorded RAG search. Kept tenant-scoped and best-effort: writing it
/// is optional observability enrichment, never a search prerequisite.
/// </summary>
public sealed record QueryLogEntry(
    Guid Id,
    string TenantId,
    string Text,
    DateTimeOffset Timestamp,
    IReadOnlyList<QueryLogResult> Results);
