using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>
/// The write-behind queue between the Redis layer (which already decided each hold) and the durable store (the recovery record). Bounded: when full
/// the oldest entry is dropped and <c>lari.budget.holds.mirror_dropped</c> is counted. Also remembers the tenants this process touched, which the
/// reconciler walks.
/// </summary>
public sealed class BudgetHoldMirrorQueue
{
    /// <summary>What a queued mirror entry asks the durable store to do.</summary>
    public enum Kind
    {
        /// <summary>Store the hold (replacing any row with the same id).</summary>
        Hold,
        /// <summary>Remove the hold.</summary>
        Release,
        /// <summary>Move the hold's expiry forward.</summary>
        Extend,
    }

    /// <summary>One pending write for the durable store.</summary>
    public sealed class Entry
    {
        /// <summary>What to apply.</summary>
        public required Kind Kind { get; init; }

        /// <summary>The tenant that owns the hold.</summary>
        public required string TenantId { get; init; }

        /// <summary>The hold the entry is about.</summary>
        public required Guid HoldId { get; init; }

        /// <summary>The hold to store; set only for <see cref="Kind.Hold"/> entries (a <see cref="Kind.Hold"/> entry without it is completed without any write).</summary>
        public BudgetHold? Hold { get; init; }

        /// <summary>The new expiry; set only for <see cref="Kind.Extend"/> entries (an <see cref="Kind.Extend"/> entry without it is completed without any write).</summary>
        public DateTimeOffset? ExpiresAt { get; init; }

        /// <summary>How often applying the entry failed; an entry that keeps failing is dropped so one poisoned row cannot block the queue.</summary>
        public int Attempts { get; set; }
    }

    private readonly object _gate = new();
    private readonly LinkedList<Entry> _entries = new();
    private readonly int _capacity;
    private readonly IBudgetHoldMetrics _metrics;
    private readonly ConcurrentDictionary<string, byte> _tenants = new(StringComparer.Ordinal);

    /// <summary>Creates the queue.</summary>
    /// <param name="options">Supplies <see cref="RedisBudgetHoldLayerOptions.MirrorQueueCapacity"/> (at least 1 is used); the defaults when <see langword="null"/>.</param>
    /// <param name="metrics">Counts the entries dropped when the queue is full; no metrics when <see langword="null"/>.</param>
    public BudgetHoldMirrorQueue(RedisBudgetHoldLayerOptions? options = null, IBudgetHoldMetrics? metrics = null)
    {
        _capacity = Math.Max(1, (options ?? new RedisBudgetHoldLayerOptions()).MirrorQueueCapacity);
        _metrics = metrics ?? IBudgetHoldMetrics.None;
    }

    /// <summary>The number of entries waiting to be applied.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    /// <summary>The tenants a hold was taken for by this process (bounded).</summary>
    public IReadOnlyCollection<string> KnownTenants => _tenants.Keys.ToArray();

    /// <summary>Remembers that this process took a hold for the tenant, so the reconciler walks it. Ignored once 10,000 tenants are remembered.</summary>
    /// <param name="tenantId">The tenant.</param>
    public void Remember(string tenantId)
    {
        if (_tenants.Count < 10_000)
        {
            _tenants.TryAdd(tenantId, 0);
        }
    }

    /// <summary>Stops tracking the tenant (the reconciler found no live holds for it).</summary>
    /// <param name="tenantId">The tenant.</param>
    public void Forget(string tenantId) => _tenants.TryRemove(tenantId, out _);

    /// <summary>Appends an entry. When the queue exceeds its capacity the oldest entries are dropped and counted as mirror drops. Thread-safe.</summary>
    /// <param name="entry">The entry to queue.</param>
    public void Enqueue(Entry entry)
    {
        lock (_gate)
        {
            _entries.AddLast(entry);
            while (_entries.Count > _capacity)
            {
                _entries.RemoveFirst();
                _metrics.MirrorDropped(1);
            }
        }
    }

    /// <summary>The entries to apply now, oldest first (they stay queued until <see cref="Complete"/>).</summary>
    public IReadOnlyList<Entry> Snapshot(int max = 500)
    {
        lock (_gate) return _entries.Take(max).ToArray();
    }

    /// <summary>Removes an applied (or abandoned) entry from the queue; does nothing when it is no longer queued.</summary>
    /// <param name="entry">The entry to remove.</param>
    public void Complete(Entry entry)
    {
        lock (_gate) _entries.Remove(entry);
    }

    /// <summary>Tells whether a <see cref="Kind.Hold"/> entry for the hold is still queued.</summary>
    /// <param name="holdId">The hold id.</param>
    /// <returns><see langword="true"/> when such an entry is queued.</returns>
    public bool HasPendingHold(Guid holdId)
    {
        lock (_gate) return _entries.Any(entry => entry.Kind == Kind.Hold && entry.HoldId == holdId);
    }
}
