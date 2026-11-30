using System.Collections.Concurrent;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// Settings of the short-lived read cache in front of <see cref="IModuleEnablementStore"/> and <see cref="IModuleConfigStore"/>.
/// Every request, run and tool call asks these two stores which modules a tenant has enabled and what a module parameter is, so
/// without a cache the stores are read thousands of times for the same few values.
/// </summary>
public sealed class ModuleStoreCacheOptions
{
    /// <summary>Default time a read is reused. Short on purpose: a change made on another replica is visible within it.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    /// <summary>False reads the stores on every call (no cache). The default is true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// How long a read is reused. A write made through this process evicts the tenant at once; a write made by another replica
    /// (or directly in the database) is seen after at most this time, so a module disabled elsewhere stops working here within it.
    /// <see cref="TimeSpan.Zero"/> disables the cache.
    /// </summary>
    public TimeSpan Ttl { get; set; } = DefaultTtl;

    internal bool IsActive => Enabled && Ttl > TimeSpan.Zero;
}

/// <summary>
/// A time-to-live cache of store reads, partitioned by tenant. Every entry carries the tenant's generation as it was before its load
/// started and is validated against the current generation on every read; a write only bumps the generation (constant time), which
/// invalidates the tenant's entries at once and also keeps a read that started before the write (and may hold the old value) from ever
/// being served, even if it finishes storing after the write. Absent values (a default enablement record, a parameter that was never set)
/// are cached like any other.
/// </summary>
internal sealed class ModuleStoreCache<TKey, TValue> where TKey : notnull
{
    // A runaway key space (a caller that probes arbitrary parameter names) must not grow without limit: past this, expired and stale
    // entries are dropped first and, if that is not enough, the cache restarts empty.
    private const int MaxEntries = 20_000;

    private readonly ConcurrentDictionary<(string Tenant, TKey Key), Entry> _entries = new();
    private readonly ConcurrentDictionary<string, long> _generations = new(StringComparer.Ordinal);
    private readonly object _pruneGate = new();
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _clock;

    public ModuleStoreCache(TimeSpan ttl, TimeProvider clock)
    {
        _ttl = ttl;
        _clock = clock;
    }

    public int Count => _entries.Count;

    public async ValueTask<TValue> GetOrLoadAsync(string tenantId, TKey key, Func<ValueTask<TValue>> load)
    {
        var now = _clock.GetUtcNow();
        var generation = Generation(tenantId);
        if (_entries.TryGetValue((tenantId, key), out var entry) && now < entry.ExpiresAt && entry.Generation == generation)
        {
            return entry.Value;
        }

        var value = await load();
        if (Generation(tenantId) == generation)
        {
            if (_entries.Count >= MaxEntries)
            {
                Prune(now);
            }

            _entries[(tenantId, key)] = new Entry(value, now + _ttl, generation);
        }

        return value;
    }

    /// <summary>Invalidates everything cached for the tenant (constant time). Called after a write, also when the write failed (its outcome is then unknown).</summary>
    public void Invalidate(string tenantId)
        => _generations.AddOrUpdate(Normalize(tenantId), 1, static (_, current) => current + 1);

    private void Prune(DateTimeOffset now)
    {
        lock (_pruneGate)
        {
            if (_entries.Count < MaxEntries)
            {
                return;
            }

            foreach (var pair in _entries)
            {
                if (now >= pair.Value.ExpiresAt || pair.Value.Generation != Generation(pair.Key.Tenant))
                {
                    _entries.TryRemove(pair);
                }
            }

            if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }
        }
    }

    // Some stores match the tenant id without case (the in-memory one), so an invalidation covers every spelling of it.
    private static string Normalize(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private long Generation(string tenantId) => _generations.TryGetValue(Normalize(tenantId), out var value) ? value : 0;

    private sealed record Entry(TValue Value, DateTimeOffset ExpiresAt, long Generation);
}

/// <summary>
/// Reuses <see cref="IModuleEnablementStore"/> reads for <see cref="ModuleStoreCacheOptions.Ttl"/> and evicts the tenant on a write.
/// Registered by <c>AddLariModuleStoreCaching</c>. Keys are the exact strings the caller passed, because the stores differ in how they
/// match case and whitespace; the cache must not decide that for them.
/// </summary>
public sealed class CachingModuleEnablementStore : IModuleEnablementStore
{
    private readonly IModuleEnablementStore _inner;
    private readonly ModuleStoreCache<string, ModuleEnablementRecord> _records;
    private readonly ModuleStoreCache<string, IReadOnlyList<ModuleEnablementRecord>> _lists;

    /// <summary>
    /// Creates the store that caches answers of <paramref name="inner"/> for <paramref name="ttl"/>.
    /// </summary>
    public CachingModuleEnablementStore(IModuleEnablementStore inner, TimeSpan ttl, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        _inner = inner;
        var time = clock ?? TimeProvider.System;
        _records = new(ttl, time);
        _lists = new(ttl, time);
    }

    /// <inheritdoc />
    public ValueTask<ModuleEnablementRecord> GetAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
        => _records.GetOrLoadAsync(tenantId, moduleName, () => _inner.GetAsync(tenantId, moduleName, cancellationToken));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => _lists.GetOrLoadAsync(tenantId, string.Empty, () => _inner.ListAsync(tenantId, cancellationToken));

    /// <inheritdoc />
    public async ValueTask UpsertAsync(ModuleEnablementRecord record, CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.UpsertAsync(record, cancellationToken);
        }
        finally
        {
            _records.Invalidate(record.TenantId);
            _lists.Invalidate(record.TenantId);
        }
    }
}

/// <summary>
/// Reuses <see cref="IModuleConfigStore"/> reads for <see cref="ModuleStoreCacheOptions.Ttl"/> and evicts the tenant on a write.
/// A parameter that is not set (a null result) is cached too: it is the common case on the hot paths.
/// </summary>
public sealed class CachingModuleConfigStore : IModuleConfigStore
{
    private readonly IModuleConfigStore _inner;
    private readonly ModuleStoreCache<(string Module, string Parameter), ModuleConfigValue?> _values;
    private readonly ModuleStoreCache<string, IReadOnlyList<ModuleConfigValue>> _lists;

    /// <summary>
    /// Creates the store that caches answers of <paramref name="inner"/> for <paramref name="ttl"/>.
    /// </summary>
    public CachingModuleConfigStore(IModuleConfigStore inner, TimeSpan ttl, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        _inner = inner;
        var time = clock ?? TimeProvider.System;
        _values = new(ttl, time);
        _lists = new(ttl, time);
    }

    /// <inheritdoc />
    public ValueTask<ModuleConfigValue?> GetAsync(string tenantId, string moduleName, string parameterName, CancellationToken cancellationToken = default)
        => _values.GetOrLoadAsync(tenantId, (moduleName, parameterName), () => _inner.GetAsync(tenantId, moduleName, parameterName, cancellationToken));

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
        => _lists.GetOrLoadAsync(tenantId, moduleName, () => _inner.ListAsync(tenantId, moduleName, cancellationToken));

    /// <inheritdoc />
    public async ValueTask UpsertAsync(ModuleConfigValue value, CancellationToken cancellationToken = default)
    {
        try
        {
            await _inner.UpsertAsync(value, cancellationToken);
        }
        finally
        {
            _values.Invalidate(value.TenantId);
            _lists.Invalidate(value.TenantId);
        }
    }
}
