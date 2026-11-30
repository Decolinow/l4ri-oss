using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Settings for the short-lived caches that tenant-aware resolvers keep for the
/// objects they build from module configuration.
/// </summary>
public sealed class ModuleResolutionCacheOptions
{
    /// <summary>The default time a resolved object is reused before the module configuration is read again.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    /// <summary>The default time a replaced or removed object stays alive before it is disposed.</summary>
    public static readonly TimeSpan DefaultRetireGrace = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a resolver reuses what it built before it reads the module configuration again. A module or
    /// parameter change takes effect within this time. <see cref="TimeSpan.Zero"/> reads the configuration on every call.
    /// </summary>
    public TimeSpan Ttl { get; set; } = DefaultTtl;

    /// <summary>
    /// How long a replaced or removed object stays alive before it is disposed, for requests that obtained it before the
    /// replacement and are still running. An object that implements <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>
    /// (a graph store handle owning a driver, a vector store client, an HTTP client) is disposed after this time, and all of
    /// them at host shutdown. Keep it longer than the longest request that uses such an object.
    /// </summary>
    public TimeSpan RetireGrace { get; set; } = DefaultRetireGrace;
}

/// <summary>
/// Keeps the object built for a key until a time-to-live elapses. Within the TTL no configuration is read. After it,
/// the caller reloads the configuration; an unchanged configuration (compared by an in-memory SHA-256 fingerprint)
/// keeps the existing object and restarts the TTL, a changed one builds a new object. A replaced or removed object that
/// is <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/> is retired to a <see cref="RetiredResourceReaper"/>:
/// it is disposed once, after the retire grace period and once no lease (<see cref="TryAcquireFresh"/>) holds it, so a call
/// that still uses it is not cut off. <see cref="DisposeAsync"/> disposes every object, served or retired.
/// </summary>
internal sealed class TenantModuleResolutionCache<TKey, TValue> : IAsyncDisposable, IDisposable
    where TKey : notnull
    where TValue : class
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _clock;
    private readonly RetiredResourceReaper _reaper;
    private bool _disposed;

    public TenantModuleResolutionCache(TimeSpan? ttl, TimeProvider? clock, TimeSpan? retireGrace = null, ILogger? logger = null)
    {
        _ttl = ttl ?? ModuleResolutionCacheOptions.DefaultTtl;
        if (_ttl < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "The cache TTL cannot be negative.");
        }

        _clock = clock ?? TimeProvider.System;
        _reaper = new RetiredResourceReaper(retireGrace, _clock, logger);
    }

    /// <summary>Number of replaced or removed objects waiting for disposal (for tests).</summary>
    internal int RetiredCount => _reaper.RetiredCount;

    /// <summary>Synchronous form of <see cref="DisposeAsync"/>.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Waits for the disposals that are running now (for tests).</summary>
    internal Task SettleAsync() => _reaper.SettleAsync();

    /// <summary>Runs the disposal of the retired objects that are due (for tests; the cache also does it on every change and on a timer).</summary>
    internal void Sweep() => _reaper.Sweep();

    public bool TryGetFresh(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && _clock.GetUtcNow() < entry.ExpiresAt)
            {
                value = (TValue)entry.Slot.Value;
                return true;
            }
        }

        value = null!;
        return false;
    }

    /// <summary>
    /// Like <see cref="TryGetFresh"/>, and keeps the object from being disposed until <paramref name="lease"/> is disposed,
    /// however long that takes and even after the object was replaced.
    /// </summary>
    public bool TryAcquireFresh(TKey key, out TValue value, out IDisposable lease)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && _clock.GetUtcNow() < entry.ExpiresAt)
            {
                value = (TValue)entry.Slot.Value;
                lease = _reaper.Acquire(entry.Slot);
                return true;
            }
        }

        value = null!;
        lease = null!;
        return false;
    }

    public TValue Store(TKey key, IReadOnlyDictionary<string, string> config, Func<TValue> create)
        => StoreCore(key, config, create, acquire: false, out _);

    /// <summary>Like <see cref="Store"/>, with a lease on the returned object (see <see cref="TryAcquireFresh"/>).</summary>
    public TValue StoreAndAcquire(TKey key, IReadOnlyDictionary<string, string> config, Func<TValue> create, out IDisposable lease)
        => StoreCore(key, config, create, acquire: true, out lease);

    private TValue StoreCore(TKey key, IReadOnlyDictionary<string, string> config, Func<TValue> create, bool acquire, out IDisposable lease)
    {
        var fingerprint = TenantModuleClientCache<TValue>.Fingerprint(config);
        if (TryReuse(key, fingerprint, acquire, out var reused, out lease))
        {
            return reused;
        }

        // Built outside the lock: a factory may be slow and must not block the other tenants.
        var built = new ResourceSlot(create());
        ResourceSlot? replaced;
        ResourceSlot winner;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var expiresAt = _clock.GetUtcNow() + _ttl;
            if (_entries.TryGetValue(key, out var existing) && existing.Fingerprint == fingerprint)
            {
                // A concurrent caller stored the same configuration first: keep that object, drop ours.
                existing.ExpiresAt = expiresAt;
                winner = existing.Slot;
                replaced = built;
            }
            else
            {
                winner = built;
                replaced = existing?.Slot;
                _entries[key] = new Entry(fingerprint, built, expiresAt);
            }

            lease = acquire ? _reaper.Acquire(winner) : null!;
        }

        if (ReferenceEquals(replaced, built))
        {
            _reaper.Discard(built);
        }
        else if (replaced is not null)
        {
            _reaper.Retire(replaced);
        }

        return (TValue)winner.Value;
    }

    private bool TryReuse(TKey key, string fingerprint, bool acquire, out TValue value, out IDisposable lease)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing) && existing.Fingerprint == fingerprint)
            {
                existing.ExpiresAt = _clock.GetUtcNow() + _ttl;
                value = (TValue)existing.Slot.Value;
                lease = acquire ? _reaper.Acquire(existing.Slot) : null!;
                return true;
            }
        }

        value = null!;
        lease = null!;
        return false;
    }

    public void Remove(TKey key)
    {
        ResourceSlot? removed = null;
        lock (_gate)
        {
            if (_entries.Remove(key, out var entry))
            {
                removed = entry.Slot;
            }
        }

        if (removed is not null)
        {
            _reaper.Retire(removed);
        }
    }

    /// <summary>Disposes every object this cache built, whether it is still served or retired, and waits for it. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        List<ResourceSlot> served;
        lock (_gate)
        {
            _disposed = true;
            served = [.. _entries.Values.Select(entry => entry.Slot)];
            _entries.Clear();
        }

        foreach (var slot in served)
        {
            _reaper.Retire(slot);
        }

        await _reaper.DisposeAsync().ConfigureAwait(false);
    }

    private sealed class Entry(string fingerprint, ResourceSlot slot, DateTimeOffset expiresAt)
    {
        public string Fingerprint { get; } = fingerprint;

        public ResourceSlot Slot { get; } = slot;

        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
    }
}
