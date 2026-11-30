using Lari.AI.Core.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// In-process vector job store: the default when no durable store is registered, and the reference the durable stores are tested
/// against. State is lost on restart, which is safe for a host that keeps its memories in process too; a durable host registers the
/// MongoDB or PostgreSQL store so a queued vector write survives a restart.
/// </summary>
public sealed class InMemoryMemoryVectorJobStore : IMemoryVectorJobStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Tenant, string Id), MemoryVectorJob> _jobs = [];

    /// <inheritdoc />
    public ValueTask EnqueueAsync(MemoryVectorJob job, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var key = (job.TenantId, job.Id);
            if (_jobs.TryGetValue(key, out var existing) && existing.State is not (MemoryVectorJobState.Failed or MemoryVectorJobState.Dead))
            {
                return ValueTask.CompletedTask;
            }

            _jobs[key] = job;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryVectorJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var queues = _jobs.Values
                .Where(job => IsDue(job, now))
                .GroupBy(job => job.TenantId, StringComparer.Ordinal)
                .OrderBy(group => group.Min(job => job.NextAttemptAt))
                .Select(group => new Queue<MemoryVectorJob>(group.OrderBy(job => job.NextAttemptAt).ThenBy(job => job.Id, StringComparer.Ordinal)))
                .ToList();
            var claimed = new List<MemoryVectorJob>();
            while (claimed.Count < limit && queues.Any(queue => queue.Count > 0))
            {
                foreach (var queue in queues)
                {
                    if (claimed.Count >= limit)
                    {
                        break;
                    }

                    if (queue.TryDequeue(out var job))
                    {
                        var leased = job with { State = MemoryVectorJobState.Running, LeaseUntil = leaseUntil, UpdatedAt = now };
                        _jobs[(leased.TenantId, leased.Id)] = leased;
                        claimed.Add(leased);
                    }
                }
            }

            return ValueTask.FromResult<IReadOnlyList<MemoryVectorJob>>(claimed);
        }
    }

    private static bool IsDue(MemoryVectorJob job, DateTimeOffset now)
        => job.State switch
        {
            MemoryVectorJobState.Pending or MemoryVectorJobState.Failed => job.NextAttemptAt <= now,
            MemoryVectorJobState.Running => job.LeaseUntil is { } lease && lease < now,
            _ => false
        };

    /// <inheritdoc />
    public ValueTask UpdateAsync(MemoryVectorJob job, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_jobs.ContainsKey((job.TenantId, job.Id)))
            {
                _jobs[(job.TenantId, job.Id)] = job with { LeaseUntil = null };
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<MemoryVectorJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_jobs.GetValueOrDefault((tenantId, jobId)));
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryVectorJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryVectorJobState>? states, int? generation, int limit, int offset,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryVectorJob> page = _jobs.Values
                .Where(job => job.TenantId == tenantId && (userId is null || job.UserId == userId)
                                                       && (generation is null || job.Generation == generation)
                                                       && (states is null || states.Count == 0 || states.Contains(job.State)))
                .OrderByDescending(job => job.UpdatedAt)
                .ThenBy(job => job.Id, StringComparer.Ordinal)
                .Skip(Math.Max(0, offset))
                .Take(Math.Max(0, limit))
                .ToList();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc />
    public ValueTask<MemoryVectorJobCounts> CountAsync(
        string tenantId, string? userId, int? generation, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var counts = _jobs.Values
                .Where(job => job.TenantId == tenantId && (userId is null || job.UserId == userId)
                                                       && (generation is null || job.Generation == generation))
                .GroupBy(job => job.State)
                .ToDictionary(group => group.Key, group => group.Count());
            return ValueTask.FromResult(new MemoryVectorJobCounts(counts));
        }
    }

    /// <inheritdoc />
    public ValueTask<int> RequeueAsync(
        string tenantId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var targets = _jobs.Values
                .Where(job => job.TenantId == tenantId
                              && job.State is MemoryVectorJobState.Failed or MemoryVectorJobState.Dead
                              && (jobIds is null || jobIds.Contains(job.Id)))
                .OrderBy(job => job.UpdatedAt)
                .ThenBy(job => job.Id, StringComparer.Ordinal)
                .Take(Math.Max(0, limit))
                .ToList();
            foreach (var job in targets)
            {
                _jobs[(job.TenantId, job.Id)] = job with
                {
                    State = MemoryVectorJobState.Pending,
                    Attempts = 0,
                    NextAttemptAt = now,
                    UpdatedAt = now,
                    ErrorCode = null,
                    LeaseUntil = null
                };
            }

            return ValueTask.FromResult(targets.Count);
        }
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteForMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Remove(job => job.TenantId == tenantId && job.MemoryId == memoryId));

    /// <inheritdoc />
    public ValueTask<int> DeleteForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Remove(job => job.TenantId == tenantId && job.UserId == userId));

    /// <inheritdoc />
    public ValueTask<int> DeleteForGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Remove(job => job.TenantId == tenantId && job.Generation == generation));

    /// <inheritdoc />
    public ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryVectorJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Remove(job => states.Contains(job.State) && job.UpdatedAt < olderThan));

    /// <inheritdoc />
    public ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var pending = _jobs.Values.Where(job => job.State == MemoryVectorJobState.Pending).ToList();
            return ValueTask.FromResult((pending.Count, pending.Count == 0 ? (DateTimeOffset?)null : pending.Min(job => job.CreatedAt)));
        }
    }

    private int Remove(Func<MemoryVectorJob, bool> predicate)
    {
        lock (_gate)
        {
            var keys = _jobs.Where(pair => predicate(pair.Value)).Select(pair => pair.Key).ToList();
            foreach (var key in keys)
            {
                _jobs.Remove(key);
            }

            return keys.Count;
        }
    }
}
