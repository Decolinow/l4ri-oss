using System.Diagnostics;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Identity.Caching;

/// <summary>
/// <see cref="IEffectiveAccessResolver"/> with the access cache in front of the store-backed resolver: the in-process layer, then the
/// shared layer, then the stores (one resolution at a time per user). A value is never trusted without its epoch and integrity check;
/// when the shared layer fails the stores answer, so the answer is never stale because the cache is down. A null (unknown user, inactive
/// account or membership) is never cached.
/// </summary>
public sealed class CachingEffectiveAccessResolver : IEffectiveAccessResolver
{
    private readonly IEffectiveAccessResolver _inner;
    private readonly AccessCacheCoordinator _cache;
    private readonly ILogger? _logger;

    /// <summary>Creates the resolver that caches what <paramref name="inner"/> resolves.</summary>
    public CachingEffectiveAccessResolver(IEffectiveAccessResolver inner, AccessCacheCoordinator cache, ILogger? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger;
    }

    /// <inheritdoc />
    public async ValueTask<EffectiveAccess?> ResolveAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
        {
            return await _inner.ResolveAsync(tenantId, userId, cancellationToken).ConfigureAwait(false);
        }

        var tenant = tenantId.Trim().ToLowerInvariant();
        var user = userId.Trim();
        var started = Stopwatch.GetTimestamp();
        var l1Key = AccessL1Cache.Key(tenant, user);

        // 1. In-process layer.
        var l1Usable = _cache.L1Usable;
        if (l1Usable)
        {
            if (_cache.L1.TryGet(l1Key, _cache.GenerationOf(tenant), out var hit))
            {
                AccessCacheCoordinator.Count("l1", "hit");
                AccessCacheCoordinator.RecordDuration("l1", started);
                return hit;
            }

            AccessCacheCoordinator.Count("l1", "miss");
        }

        // 2. Shared layer: one round trip returns the epoch and the value.
        long epoch = -1;
        if (_cache.Circuit.IsOpen)
        {
            LariDiagnostics.AccessCacheFallbackCounter.Add(1, new KeyValuePair<string, object?>("operation", "get"));
        }
        else
        {
            try
            {
                await _cache.FlushPendingAsync(cancellationToken).ConfigureAwait(false);
                var read = await _cache.CallAsync(token => _cache.Backend.ReadAsync(tenant, user, token), cancellationToken).ConfigureAwait(false);
                _cache.Observe(tenant, read.Epoch);
                if (read.Epoch < _cache.MaxEpochSeen(tenant))
                {
                    // An epoch older than one already seen is not a state the shared layer can be in (it was flushed or restored): do not
                    // use or write anything for this request, and recover instead of staying degraded for ever.
                    LariDiagnostics.AccessCachePopulateSkippedCounter.Add(1, new KeyValuePair<string, object?>("reason", "epoch_changed"));
                    await _cache.RecoverFromEpochRegressionAsync(tenant, read.Epoch, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    epoch = read.Epoch;
                    if (_cache.SharedValues)
                    {
                        var generation = _cache.GenerationOf(tenant);
                        if (read.Value is not null)
                        {
                            var opened = _cache.Codec.TryOpen(tenant, user, read.Epoch, read.Value, out var tampered);
                            if (opened is not null)
                            {
                                AccessCacheCoordinator.Count("l2", "hit");
                                if (_cache.L1Usable)
                                {
                                    _cache.L1.Set(l1Key, opened, generation, _cache.Options.L1Ttl);
                                }

                                AccessCacheCoordinator.RecordDuration("l2", started);
                                return opened;
                            }

                            if (tampered)
                            {
                                LariDiagnostics.AccessCacheTamperCounter.Add(1);
                                _logger?.LogWarning("An access cache value failed its integrity check and was ignored (tenant {TenantId}).", tenant);
                            }
                        }

                        AccessCacheCoordinator.Count("l2", "miss");
                    }
                }
            }
            catch (Exception exception) when (AccessCacheCoordinator.IsBackendFailure(exception, cancellationToken))
            {
                _cache.CountFailure("get", exception);
                epoch = -1;
            }
        }

        // 3. The stores, once per (tenant, user, epoch, generation).
        var captured = _cache.GenerationOf(tenant);
        var key = new AccessCacheCoordinator.FlightKey(tenant, user, epoch, captured);
        return await _cache.SingleFlightAsync(
            key,
            () => ResolveFromStoresAsync(tenant, user, epoch, captured, l1Key, started),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<EffectiveAccess?> ResolveFromStoresAsync(
        string tenant,
        string user,
        long epoch,
        AccessCacheCoordinator.Generation captured,
        string l1Key,
        long started)
    {
        // The stores' answer is the truth; an own bound keeps one hung read from pinning every waiter of this flight.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var access = await _inner.ResolveAsync(tenant, user, timeout.Token).ConfigureAwait(false);
        AccessCacheCoordinator.Count("store", access is null ? "miss" : "hit");
        AccessCacheCoordinator.RecordDuration("store", started);
        if (access is null)
        {
            return null;
        }

        // Anything invalidated while the stores were read may have been read before the change: serve it, store nothing.
        if (_cache.GenerationOf(tenant) != captured)
        {
            LariDiagnostics.AccessCachePopulateSkippedCounter.Add(1, new KeyValuePair<string, object?>("reason", "epoch_changed"));
            return access;
        }

        var stored = true;
        if (_cache.SharedValues && epoch >= 0 && !_cache.Circuit.IsOpen)
        {
            try
            {
                var value = _cache.Codec.Seal(tenant, user, epoch, access);
                var outcome = await _cache.CallAsync(
                    token => _cache.Backend.WriteAsync(tenant, user, epoch, value, token),
                    CancellationToken.None).ConfigureAwait(false);
                if (outcome != AccessCacheWriteOutcome.Stored)
                {
                    stored = false;
                    LariDiagnostics.AccessCachePopulateSkippedCounter.Add(
                        1,
                        new KeyValuePair<string, object?>("reason", outcome == AccessCacheWriteOutcome.Skipped ? "pressure" : "epoch_changed"));
                }
            }
            catch (Exception exception)
            {
                _cache.CountFailure("populate", exception);
                stored = false;
            }
        }

        if (stored && _cache.L1Usable && _cache.GenerationOf(tenant) == captured)
        {
            _cache.L1.Set(l1Key, access, captured, _cache.Options.L1Ttl);
        }

        return access;
    }
}

/// <summary>The invalidator of a host with the access cache (see <see cref="AccessCacheCoordinator.InvalidateAsync"/>).</summary>
public sealed class CachingAccessInvalidator(AccessCacheCoordinator cache) : IAccessInvalidator
{
    /// <inheritdoc />
    public ValueTask InvalidateTenantAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        => cache.InvalidateAsync(tenantId, reason, afterWrite: false, cancellationToken);

    /// <inheritdoc />
    public ValueTask InvalidateAfterWriteAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        => cache.InvalidateAsync(tenantId, reason, afterWrite: true, cancellationToken);
}
