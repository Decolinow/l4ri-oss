using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// In-process job store: the default when no durable store is registered, and the reference the durable stores are tested against.
/// State is lost on restart, which is safe: no backfill exists, and a lost job leaves the memory without a graph until it is saved again.
/// </summary>
public sealed class InMemoryMemoryGraphJobStore : IMemoryGraphJobStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Tenant, string Id), MemoryGraphJob> _jobs = [];

    /// <inheritdoc />
    public ValueTask EnqueueAsync(MemoryGraphJob job, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var key = (job.TenantId, job.Id);
            if (_jobs.TryGetValue(key, out var existing) && existing.State is not (MemoryGraphJobState.Failed or MemoryGraphJobState.Dead
                or MemoryGraphJobState.SkippedBudget or MemoryGraphJobState.SkippedDisabled))
            {
                return ValueTask.CompletedTask;
            }

            _jobs[key] = job;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryGraphJob>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int limit, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var queues = _jobs.Values
                .Where(job => IsDue(job, now))
                .GroupBy(job => job.TenantId, StringComparer.Ordinal)
                .OrderBy(group => group.Min(job => job.NextAttemptAt))
                .Select(group => new Queue<MemoryGraphJob>(group.OrderBy(job => job.NextAttemptAt).ThenBy(job => job.Id, StringComparer.Ordinal)))
                .ToList();
            var claimed = new List<MemoryGraphJob>();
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
                        var leased = job with { State = MemoryGraphJobState.Running, LeaseUntil = leaseUntil, UpdatedAt = now };
                        _jobs[(leased.TenantId, leased.Id)] = leased;
                        claimed.Add(leased);
                    }
                }
            }

            return ValueTask.FromResult<IReadOnlyList<MemoryGraphJob>>(claimed);
        }
    }

    private static bool IsDue(MemoryGraphJob job, DateTimeOffset now)
        => job.State switch
        {
            MemoryGraphJobState.Pending or MemoryGraphJobState.Failed => job.NextAttemptAt <= now,
            MemoryGraphJobState.Running => job.LeaseUntil is { } lease && lease < now,
            _ => false
        };

    /// <inheritdoc />
    public ValueTask UpdateAsync(MemoryGraphJob job, CancellationToken cancellationToken = default)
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
    public ValueTask<MemoryGraphJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return ValueTask.FromResult(_jobs.GetValueOrDefault((tenantId, jobId)));
        }
    }

    /// <inheritdoc />
    public ValueTask<MemoryGraphJob?> GetByMemoryAsync(string tenantId, string memoryId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var job = _jobs.Values
                .Where(candidate => candidate.TenantId == tenantId && candidate.MemoryId == memoryId)
                .OrderByDescending(candidate => candidate.CreatedAt)
                .FirstOrDefault();
            return ValueTask.FromResult(job);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryGraphJob>> ListAsync(
        string tenantId, string? userId, IReadOnlyCollection<MemoryGraphJobState>? states, int limit, int offset,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryGraphJob> page = _jobs.Values
                .Where(job => job.TenantId == tenantId && (userId is null || job.UserId == userId)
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
    public ValueTask<MemoryGraphJobCounts> CountAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var counts = _jobs.Values
                .Where(job => job.TenantId == tenantId && (userId is null || job.UserId == userId))
                .GroupBy(job => job.State)
                .ToDictionary(group => group.Key, group => group.Count());
            return ValueTask.FromResult(new MemoryGraphJobCounts(counts));
        }
    }

    /// <inheritdoc />
    public ValueTask<int> RequeueAsync(
        string tenantId, string? userId, IReadOnlyCollection<string>? jobIds, int limit, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var targets = _jobs.Values
                .Where(job => job.TenantId == tenantId
                              && job.State is MemoryGraphJobState.Failed or MemoryGraphJobState.Dead
                                  or MemoryGraphJobState.SkippedBudget or MemoryGraphJobState.SkippedDisabled
                              && (userId is null || job.UserId == userId)
                              && (jobIds is null || jobIds.Contains(job.Id)))
                .OrderBy(job => job.UpdatedAt)
                .Take(Math.Max(0, limit))
                .ToList();
            foreach (var job in targets)
            {
                _jobs[(job.TenantId, job.Id)] = job with
                {
                    State = MemoryGraphJobState.Pending,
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
    public ValueTask<int> PurgeAsync(
        IReadOnlyCollection<MemoryGraphJobState> states, DateTimeOffset olderThan, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Remove(job => states.Contains(job.State) && job.UpdatedAt < olderThan));

    /// <inheritdoc />
    public ValueTask<(int Pending, DateTimeOffset? OldestPending)> GetQueueStatsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var pending = _jobs.Values.Where(job => job.State == MemoryGraphJobState.Pending).ToList();
            return ValueTask.FromResult((pending.Count, pending.Count == 0 ? (DateTimeOffset?)null : pending.Min(job => job.CreatedAt)));
        }
    }

    private int Remove(Func<MemoryGraphJob, bool> predicate)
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
