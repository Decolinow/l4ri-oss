namespace Lari.AI.Core.Memory.Vector;

/// <summary>The state of a vector write job.</summary>
public enum MemoryVectorJobState
{
    /// <summary>Waiting to be claimed by a worker.</summary>
    Pending,
    /// <summary>Claimed by a worker.</summary>
    Running,

    /// <summary>The vector is in the collection of its generation.</summary>
    Done,

    /// <summary>Failed, will be retried at <see cref="MemoryVectorJob.NextAttemptAt"/>.</summary>
    Failed,

    /// <summary>Failed for good (attempts used up or a configuration error). Kept for the retention window (7 days), then purged.</summary>
    Dead
}

/// <summary>Why a vector write job exists.</summary>
public enum MemoryVectorJobKind
{
    /// <summary>The vector write of a save that could not be made when the memory was saved (outbox).</summary>
    Write,

    /// <summary>A memory that was written before the vector tier was enabled.</summary>
    Backfill,

    /// <summary>A memory re-embedded into a new generation.</summary>
    Reindex
}

/// <summary>
/// One vector write: embed memory <see cref="MemoryId"/> of <see cref="UserId"/> and store it in the collection of
/// <see cref="Generation"/>. The memory text is NOT kept in the job: the worker reads the memory from the full-text tier, so an erased
/// memory leaves no text behind and a job for it ends as done without writing. The key is (tenant, memory, generation).
/// </summary>
public sealed record MemoryVectorJob(
    string Id,
    string TenantId,
    string UserId,
    string MemoryId,
    int Generation,
    MemoryVectorJobKind Kind,
    MemoryVectorJobState State,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>When the worker's lease on a running job ends; <c>null</c> when it is not claimed.</summary>
    public DateTimeOffset? LeaseUntil { get; init; }

    /// <summary>A code such as <c>provider_error</c>, <c>budget_blocked</c> or <c>dimension_mismatch</c>; never text from the model or the memory.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Why the job was queued (<c>provider_error</c>, <c>budget_blocked</c>, <c>store_unavailable</c>, <c>backfill</c>, <c>reindex</c>).</summary>
    public string? Reason { get; init; }

    /// <summary>The agent that saved the memory; <c>null</c> when unknown.</summary>
    public string? AgentId { get; init; }

    /// <summary>Name of that agent at the time of the save.</summary>
    public string? AgentName { get; init; }

    /// <summary>The session in which the memory was saved.</summary>
    public string? SessionId { get; init; }

    /// <summary>The run in which the memory was saved.</summary>
    public string? RunId { get; init; }

    /// <summary>The identifier of a job with this key: the same memory in the same generation is one job.</summary>
    public static string BuildId(string tenantId, string memoryId, int generation)
        => $"{tenantId.Trim().ToLowerInvariant()}|{memoryId.Trim()}|g{generation}";
}

/// <summary>The jobs of a tenant (or user, or generation) counted by state.</summary>
public sealed record MemoryVectorJobCounts(IReadOnlyDictionary<MemoryVectorJobState, int> ByState)
{
    /// <summary>The number of jobs in the state; 0 when there are none.</summary>
    public int Get(MemoryVectorJobState state) => ByState.TryGetValue(state, out var count) ? count : 0;
}

/// <summary>The vector write queue the save path and the re-embedding write to. An enqueue failure never fails a save.</summary>
public interface IMemoryVectorJobQueue
{
    /// <summary>Adds a pending job; a job with the same id that is not failed or dead is kept as it is (idempotent).</summary>
    ValueTask EnqueueAsync(MemoryVectorJob job, CancellationToken cancellationToken = default);
}

/// <summary>Durable state of the vector write jobs, visible also while the vector store or the embedding provider is down.</summary>
public interface IMemoryVectorJobStore : IMemoryVectorJobQueue
{
    /// <summary>
    /// Claims up to <paramref name="limit"/> due jobs (pending, or failed whose next attempt is due, or running with an expired lease)
    /// with an atomic lease until <paramref name="leaseUntil"/>, round-robin by tenant so one backlog cannot starve another.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryVectorJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default);

    /// <summary>Writes the outcome of a claimed job (state, attempts, next attempt, error code) and clears the lease.</summary>
    ValueTask UpdateAsync(MemoryVectorJob job, CancellationToken cancellationToken = default);

    /// <summary>Returns the job of the tenant, or <c>null</c>.</summary>
    ValueTask<MemoryVectorJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the jobs of the tenant (optionally of one user and one generation) in the given states, a page of <paramref name="limit"/> starting at <paramref name="offset"/>.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryVectorJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryVectorJobState>? states, int? generation, int limit, int offset,
        CancellationToken cancellationToken = default);

    /// <summary>Counts by state; <paramref name="generation"/> narrows to one generation (the progress of a run).</summary>
    ValueTask<MemoryVectorJobCounts> CountAsync(
        string tenantId, string? userId, int? generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts the failed and dead jobs of <paramref name="jobIds"/> (or, when null, of the tenant, at most <paramref name="limit"/>) back to
    /// pending with zero attempts. Returns how many were queued.
    /// </summary>
    ValueTask<int> RequeueAsync(
        string tenantId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Removes every job of the memory (an erased memory must not be re-created by a retry). Returns how many.</summary>
    ValueTask<int> DeleteForMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default);

    /// <summary>Removes every job of the user. Returns how many.</summary>
    ValueTask<int> DeleteForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Removes the jobs of one generation of the tenant (a cancelled re-embedding). Returns how many.</summary>
    ValueTask<int> DeleteForGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default);

    /// <summary>Removes the jobs in <paramref name="states"/> last updated before <paramref name="olderThan"/> (the retention of dead and done jobs). Returns how many.</summary>
    ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryVectorJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default);

    /// <summary>The oldest pending job's creation time and the pending count, for the queue gauges.</summary>
    ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default);
}

/// <summary>Durable embedding state of the tenants (the profile in force and the re-embedding run).</summary>
public interface IMemoryEmbeddingStateStore
{
    /// <summary>Returns the embedding state of the tenant, or <c>null</c> when it has none.</summary>
    ValueTask<MemoryEmbeddingState?> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Writes the state of the tenant (replaces it).</summary>
    ValueTask UpsertAsync(MemoryEmbeddingState state, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="state"/> only when the stored state still has <paramref name="expectedUpdatedAt"/> as its time of last change
    /// (null: the tenant has no state yet). Returns false when another instance changed it first: the caller reads again and retries.
    /// </summary>
    ValueTask<bool> TryReplaceAsync(
        MemoryEmbeddingState state, DateTimeOffset? expectedUpdatedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims the state of a tenant whose run is Pending, or Running with an expired lease, with an atomic lease until
    /// <paramref name="leaseUntil"/>; null when none is due. Several instances may call it: one gets each run.
    /// </summary>
    ValueTask<MemoryEmbeddingState?> ClaimRunAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default);

    /// <summary>The states that have a run in one of <paramref name="states"/> (for the status of the queue and the gauges).</summary>
    ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithRunsAsync(
        IReadOnlyCollection<MemoryReindexState> states, CancellationToken cancellationToken = default);

    /// <summary>The states that have at least one <see cref="MemoryEmbeddingState.PendingPurges"/> entry (the generations the re-embedding service still has to drop).</summary>
    ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithPendingPurgesAsync(CancellationToken cancellationToken = default);
}
