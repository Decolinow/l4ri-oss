using Lari.AI.Core.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// In-process <see cref="IMemoryEmbeddingStateStore"/>: the default when no durable store is registered, and the reference the durable
/// stores are tested against. Tenant ids are normalised with <c>Trim().ToLowerInvariant()</c> like the other memory policy stores.
/// </summary>
public sealed class InMemoryMemoryEmbeddingStateStore : IMemoryEmbeddingStateStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, MemoryEmbeddingState> _states = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<MemoryEmbeddingState?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        lock (_gate)
        {
            return ValueTask.FromResult(_states.GetValueOrDefault(Normalize(tenantId)));
        }
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(MemoryEmbeddingState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        lock (_gate)
        {
            _states[Normalize(state.TenantId)] = state;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> TryReplaceAsync(
        MemoryEmbeddingState state, DateTimeOffset? expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        lock (_gate)
        {
            var key = Normalize(state.TenantId);
            var found = _states.TryGetValue(key, out var current);
            var matches = expectedUpdatedAt is null ? !found : found && current!.UpdatedAt == expectedUpdatedAt;
            if (!matches)
            {
                return ValueTask.FromResult(false);
            }

            _states[key] = state;
            return ValueTask.FromResult(true);
        }
    }

    /// <inheritdoc />
    public ValueTask<MemoryEmbeddingState?> ClaimRunAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            string? chosenKey = null;
            MemoryEmbeddingState? chosen = null;
            foreach (var (key, state) in _states)
            {
                if (state.Run is not { } run || !IsDue(run, now))
                {
                    continue;
                }

                if (chosen is null
                    || run.CreatedAt < chosen.Run!.CreatedAt
                    || (run.CreatedAt == chosen.Run.CreatedAt && string.CompareOrdinal(key, chosenKey) < 0))
                {
                    chosenKey = key;
                    chosen = state;
                }
            }

            if (chosen is null || chosenKey is null)
            {
                return ValueTask.FromResult<MemoryEmbeddingState?>(null);
            }

            var current = chosen.Run!;
            var claimed = chosen with
            {
                Run = current with
                {
                    State = current.State == MemoryReindexState.Pending ? MemoryReindexState.Running : current.State,
                    LeaseUntil = leaseUntil
                },
                UpdatedAt = now
            };
            _states[chosenKey] = claimed;
            return ValueTask.FromResult<MemoryEmbeddingState?>(claimed);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithRunsAsync(
        IReadOnlyCollection<MemoryReindexState> states, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryEmbeddingState> result = _states.Values
                .Where(state => state.Run is { } run && states.Contains(run.State))
                .OrderBy(state => state.TenantId, StringComparer.Ordinal)
                .ToList();
            return ValueTask.FromResult(result);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithPendingPurgesAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryEmbeddingState> result = _states.Values
                .Where(state => state.PendingPurges is { Count: > 0 })
                .OrderBy(state => state.TenantId, StringComparer.Ordinal)
                .ToList();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A pending or running run is due when nobody holds a lease on it (none was ever set, or it expired).</summary>
    private static bool IsDue(MemoryReindexRun run, DateTimeOffset now)
        => run.State is MemoryReindexState.Pending or MemoryReindexState.Running
           && (run.LeaseUntil is null || run.LeaseUntil < now);

    private static string Normalize(string tenantId) => tenantId.Trim().ToLowerInvariant();
}
