namespace Lari.AI.Core.Memory.Graph;

/// <summary>The state of a memory graph extraction job.</summary>
public enum MemoryGraphJobState
{
    /// <summary>Waiting to be claimed by a worker.</summary>
    Pending,
    /// <summary>Claimed by a worker.</summary>
    Running,

    /// <summary>Done, entities or relations were stored.</summary>
    Done,

    /// <summary>Done, the memory states nothing the vocabulary covers.</summary>
    Empty,

    /// <summary>Failed, will be retried at <see cref="MemoryGraphJob.NextAttemptAt"/>.</summary>
    Failed,

    /// <summary>Failed for good (attempts used up or a final error). Kept for the retention window, then purged.</summary>
    Dead,

    /// <summary>A used-up budget skipped the call; a re-extraction run picks it up.</summary>
    SkippedBudget,

    /// <summary>No chat provider or the feature was off when the job ran.</summary>
    SkippedDisabled
}

/// <summary>One extraction job for one memory. The key is (tenant, memory, content hash, extractor version).</summary>
public sealed record MemoryGraphJob(
    string Id,
    string TenantId,
    string UserId,
    string MemoryId,
    string ContentHash,
    string ExtractorVersion,
    MemoryGraphJobState State,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>When the worker's lease on a running job ends; <c>null</c> when it is not claimed.</summary>
    public DateTimeOffset? LeaseUntil { get; init; }

    /// <summary>A code such as <c>invalid_answer</c>; never text from the model or the memory.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>What the extraction stored; <c>null</c> until the job finishes.</summary>
    public ExtractionStats? Counts { get; init; }

    /// <summary>The agent that saved the memory; <c>null</c> when unknown.</summary>
    public string? AgentId { get; init; }

    /// <summary>Name of that agent at the time of the save.</summary>
    public string? AgentName { get; init; }

    /// <summary>The session in which the memory was saved.</summary>
    public string? SessionId { get; init; }

    /// <summary>The run in which the memory was saved.</summary>
    public string? RunId { get; init; }
}

/// <summary>The jobs of a tenant (or user) counted by state.</summary>
public sealed record MemoryGraphJobCounts(IReadOnlyDictionary<MemoryGraphJobState, int> ByState)
{
    /// <summary>The number of jobs in the state; 0 when there are none.</summary>
    public int Get(MemoryGraphJobState state) => ByState.TryGetValue(state, out var count) ? count : 0;
}

/// <summary>The extraction job queue the save path writes to. An enqueue failure never fails the save.</summary>
public interface IMemoryGraphJobQueue
{
    /// <summary>Adds a pending job; a job with the same key that is not failed or dead is kept as it is (idempotent).</summary>
    ValueTask EnqueueAsync(MemoryGraphJob job, CancellationToken cancellationToken = default);
}

/// <summary>Durable state of the extraction jobs, visible also while the graph store is down.</summary>
public interface IMemoryGraphJobStore : IMemoryGraphJobQueue
{
    /// <summary>
    /// Claims up to <paramref name="limit"/> due jobs (pending, or failed whose next attempt is due, or running with an expired lease)
    /// with an atomic lease until <paramref name="leaseUntil"/>, round-robin by tenant so one backlog cannot starve another.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryGraphJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default);

    /// <summary>Writes the outcome of a claimed job (state, attempts, next attempt, error code, counts) and clears the lease.</summary>
    ValueTask UpdateAsync(MemoryGraphJob job, CancellationToken cancellationToken = default);

    /// <summary>Returns the job of the tenant, or <c>null</c>.</summary>
    ValueTask<MemoryGraphJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default);

    /// <summary>Returns the job of the memory, or <c>null</c>.</summary>
    ValueTask<MemoryGraphJob?> GetByMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the jobs of the tenant (optionally of one user) in the given states, a page of <paramref name="limit"/> starting at <paramref name="offset"/>.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryGraphJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryGraphJobState>? states, int limit, int offset,
        CancellationToken cancellationToken = default);

    /// <summary>Counts the jobs of the tenant (optionally of one user) by state.</summary>
    ValueTask<MemoryGraphJobCounts> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts the failed, dead or skipped jobs of <paramref name="jobIds"/> (or, when null, of the user, at most <paramref name="limit"/>)
    /// back to pending with zero attempts. Returns how many were queued.
    /// </summary>
    ValueTask<int> RequeueAsync(
        string tenantId, string? userId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>Removes every job of the memory. Returns how many.</summary>
    ValueTask<int> DeleteForMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default);

    /// <summary>Removes every job of the user. Returns how many.</summary>
    ValueTask<int> DeleteForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default);

    /// <summary>Removes the jobs in <paramref name="states"/> last updated before <paramref name="olderThan"/> (the retention of failed and dead jobs). Returns how many.</summary>
    ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryGraphJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default);

    /// <summary>The oldest pending job's creation time and the pending count, for the queue gauges.</summary>
    ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default);
}
