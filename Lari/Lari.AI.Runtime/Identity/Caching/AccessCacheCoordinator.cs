using System.Collections.Concurrent;
using System.Diagnostics;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Identity.Caching;

/// <summary>
/// The state the caching resolver and the caching invalidator share: the options, the shared layer (<see cref="IAccessCacheBackend"/>),
/// the in-process layer, the circuit, a generation per tenant, and the rules that keep the cache from ever being trusted blindly.
/// </summary>
/// <remarks>
/// The rules, in one place. (1) The tenant epoch (kept by the shared layer) is the authority; an entry is valid only under the epoch it
/// was computed under. (2) The in-process layer validates with a local generation per tenant that goes up on every local invalidation,
/// every announcement from another process and every epoch increase a read observes, so one counter kills all entries of a tenant.
/// (3) The in-process layer is used only while the announcement feed is healthy and the circuit is closed. (4) A value is stored only if
/// the epoch (shared layer) and the generation (this process) are unchanged since before the stores were read. (5) Anything the cache
/// cannot answer is answered by the stores; nothing is ever granted from a value that failed a check. (6) A failed invalidation is
/// counted, logged, remembered and retried when the shared layer answers again; in strict mode the first one fails the write.
/// </remarks>
public sealed class AccessCacheCoordinator : IAccessChangeNotifier, IDisposable
{
    private sealed class TenantState
    {
        public readonly object Gate = new();
        public long Generation;
        public long MaxEpoch;
        public int Recovering;
    }

    internal readonly record struct Generation(long Global, long Tenant);

    internal readonly record struct FlightKey(string Tenant, string User, long Epoch, Generation Generation);

    private readonly ConcurrentDictionary<string, TenantState> _tenants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<FlightKey, Lazy<Task<EffectiveAccess?>>> _flights = new();
    private readonly ConcurrentDictionary<string, byte> _pendingBumps = new(StringComparer.Ordinal);
    private readonly ILogger? _logger;
    private readonly Lazy<AccessCacheValueCodec> _codec;
    private long _globalGeneration;

    /// <summary>Creates the coordinator for the cache mode, backend and value codec.</summary>
    public AccessCacheCoordinator(
        AccessCacheOptions options,
        AccessCacheMode mode,
        IAccessCacheBackend backend,
        AccessCacheValueCodec codec,
        TimeProvider? clock = null,
        ILogger? logger = null)
        : this(options, mode, backend, () => codec ?? throw new ArgumentNullException(nameof(codec)), clock, logger)
    {
    }

    /// <summary>The integrity key is derived when the first value needs it (the host's secret is read then, not at registration).</summary>
    public AccessCacheCoordinator(
        AccessCacheOptions options,
        AccessCacheMode mode,
        IAccessCacheBackend backend,
        Func<AccessCacheValueCodec> codecFactory,
        TimeProvider? clock = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(codecFactory);
        options.Validate();
        Options = options;
        Mode = mode;
        Backend = backend;
        _codec = new Lazy<AccessCacheValueCodec>(codecFactory, LazyThreadSafetyMode.ExecutionAndPublication);
        Clock = clock ?? TimeProvider.System;
        _logger = logger;
        Circuit = new AccessCacheCircuit(Clock, options.CircuitOpen);
        L1 = new AccessL1Cache(options.L1MaxEntries, Clock);
        Backend.Invalidated += OnNotice;
        LariDiagnostics.AccessCacheL1EntriesProvider = () => L1.Count;
    }

    /// <summary>The cache options.</summary>
    public AccessCacheOptions Options { get; }

    /// <summary>The mode that runs (never <see cref="AccessCacheMode.Auto"/>).</summary>
    public AccessCacheMode Mode { get; }

    /// <summary>The shared cache backend.</summary>
    public IAccessCacheBackend Backend { get; }

    /// <summary>The codec that seals and opens the cached values.</summary>
    public AccessCacheValueCodec Codec => _codec.Value;

    /// <summary>The clock.</summary>
    public TimeProvider Clock { get; }

    /// <summary>The circuit that stops asking the shared layer after a failure.</summary>
    public AccessCacheCircuit Circuit { get; }

    internal AccessL1Cache L1 { get; }

    /// <inheritdoc />
    public event Action<string?>? TenantAccessChanged;

    /// <summary>True when the in-process layer may serve now: enabled, the feed is healthy and the shared layer is not failing.</summary>
    internal bool L1Usable => Options.L1Ttl > TimeSpan.Zero && Backend.IsInvalidationFeedHealthy && !Circuit.IsOpen;

    /// <summary>True when the shared layer stores values (the process backend keeps only epochs).</summary>
    internal bool SharedValues => Mode == AccessCacheMode.Redis;

    /// <summary>A summary for the system status page.</summary>
    public AccessCacheStatus Status => new(
        Mode.ToString().ToLowerInvariant(),
        Circuit.IsOpen ? "open" : "closed",
        Backend.IsInvalidationFeedHealthy ? "healthy" : "unhealthy",
        L1.Count,
        Options.Strict,
        ProcessModeNote);

    /// <summary>The worst case of an in-process cache that no other instance is told about: another instance serves its entry until it expires.</summary>
    public static string ProcessModeNoteFor(TimeSpan l1Ttl)
        => $"In-process cache without Redis: a change of access is seen at once by this instance, and by any other instance only when its cached entry expires, after at most {l1Ttl.TotalSeconds:0} s. Run a single instance, configure Redis, or set Lari:Access:Cache:Mode to off.";

    private string? ProcessModeNote => Mode == AccessCacheMode.Process && Options.L1Ttl > TimeSpan.Zero ? ProcessModeNoteFor(Options.L1Ttl) : null;

    internal Generation GenerationOf(string tenant) => new(Interlocked.Read(ref _globalGeneration), State(tenant).Generation);

    internal long MaxEpochSeen(string tenant) => State(tenant).MaxEpoch;

    /// <summary>Records an epoch a read or a bump returned. A higher one than ever seen means someone invalidated: the tenant's entries die.</summary>
    internal void Observe(string tenant, long epoch)
    {
        var state = State(tenant);
        lock (state.Gate)
        {
            if (epoch > state.MaxEpoch)
            {
                state.MaxEpoch = epoch;
                state.Generation++;
            }
        }
    }

    /// <summary>Kills every in-process entry of the tenant synchronously (the part of an invalidation that never fails).</summary>
    internal void InvalidateLocal(string tenant)
    {
        var state = State(tenant);
        lock (state.Gate)
        {
            state.Generation++;
        }

        TenantAccessChanged?.Invoke(tenant);
    }

    private void OnNotice(AccessInvalidationNotice notice)
    {
        if (notice.TenantId is null)
        {
            Interlocked.Increment(ref _globalGeneration);
            L1.Clear();
            TenantAccessChanged?.Invoke(null);
            return;
        }

        var state = State(notice.TenantId);
        bool raised;
        lock (state.Gate)
        {
            raised = notice.Epoch > state.MaxEpoch;
            if (raised)
            {
                state.MaxEpoch = notice.Epoch;
            }

            // A message is always an invalidation, even one this process already saw the epoch of: the generation goes up.
            state.Generation++;
        }

        if (raised)
        {
            TenantAccessChanged?.Invoke(notice.TenantId);
        }
    }

    /// <summary>
    /// The shared layer answered with an epoch older than one this process already saw: it was flushed, restarted without persistence or
    /// restored from a backup. What it holds cannot be trusted to be current (a value restored from a backup could predate a revocation), so
    /// the tenant's in-process entries die, the regression is counted and logged, and the epoch is bumped once: every value stored under
    /// the restored epoch or an older one no longer matches, and only values written after the bump are valid. The bumped epoch becomes the
    /// new baseline (the old one belongs to a history the shared layer no longer has). The caller serves this request from the stores; if the
    /// bump fails the stores keep answering, so the failure mode is a slower lookup, never a stale grant, and the next request tries again.
    /// </summary>
    internal async ValueTask RecoverFromEpochRegressionAsync(string tenant, long observedEpoch, CancellationToken cancellationToken)
    {
        var state = State(tenant);
        if (Interlocked.CompareExchange(ref state.Recovering, 1, 0) != 0)
        {
            return;
        }

        try
        {
            long seen;
            lock (state.Gate)
            {
                seen = state.MaxEpoch;
                state.Generation++;
            }

            LariDiagnostics.AccessCacheEpochRegressionsCounter.Add(1);
            _logger?.LogWarning(
                "The access cache backend answered with epoch {Observed} for tenant {TenantId}, older than epoch {Seen} already seen: the shared layer was flushed or restored. Dropping the tenant's in-process entries and bumping the epoch; the stores answer meanwhile.",
                observedEpoch,
                tenant,
                seen);
            try
            {
                var epoch = await CallAsync(token => Backend.BumpAsync(tenant, token), cancellationToken).ConfigureAwait(false);
                lock (state.Gate)
                {
                    state.MaxEpoch = epoch;
                    state.Generation++;
                }

                _pendingBumps.TryRemove(tenant, out _);
            }
            catch (Exception exception) when (IsBackendFailure(exception, cancellationToken))
            {
                CountFailure("recover", exception);
            }
        }
        finally
        {
            Volatile.Write(ref state.Recovering, 0);
        }
    }

    private TenantState State(string tenant) => _tenants.GetOrAdd(tenant, static _ => new TenantState());

    /// <summary>Calls the shared layer within <see cref="AccessCacheOptions.RedisTimeout"/>; a slower call is a failure (<see cref="TimeoutException"/>).</summary>
    internal async ValueTask<T> CallAsync<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(Options.RedisTimeout);
        try
        {
            return await call(linked.Token).AsTask().WaitAsync(Options.RedisTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The access cache backend did not answer in time.");
        }
    }

    /// <summary>The caller's own cancellation is not a failure of the shared layer.</summary>
    internal static bool IsBackendFailure(Exception exception, CancellationToken cancellationToken)
        => !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    internal void CountFailure(string operation, Exception exception)
    {
        Circuit.Trip();
        LariDiagnostics.AccessCacheFallbackCounter.Add(1, new KeyValuePair<string, object?>("operation", operation));
        _logger?.LogWarning(exception, "The access cache backend failed on {Operation}; the stores answer until it recovers.", operation);
    }

    /// <summary>One flight per (tenant, user, epoch, generation): a request that arrives after an invalidation never joins a lookup that started before it.</summary>
    internal async ValueTask<EffectiveAccess?> SingleFlightAsync(
        FlightKey key,
        Func<Task<EffectiveAccess?>> work,
        CancellationToken cancellationToken)
    {
        var lazy = _flights.GetOrAdd(
            key,
            k => new Lazy<Task<EffectiveAccess?>>(() => RunFlightAsync(k, work), LazyThreadSafetyMode.ExecutionAndPublication));
        return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<EffectiveAccess?> RunFlightAsync(FlightKey key, Func<Task<EffectiveAccess?>> work)
    {
        try
        {
            return await Task.Run(work).ConfigureAwait(false);
        }
        finally
        {
            _flights.TryRemove(key, out _);
        }
    }

    /// <summary>The invalidation (see <see cref="IAccessInvalidator"/>): local first and synchronously, then the shared layer with retries.</summary>
    internal async ValueTask InvalidateAsync(string tenantId, string reason, bool afterWrite, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return;
        }

        var tenant = tenantId.Trim().ToLowerInvariant();
        LariDiagnostics.AccessCacheInvalidationsCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
        InvalidateLocal(tenant);

        var attempts = Circuit.IsOpen && !Options.Strict ? 1 : 3;
        Exception? last = null;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                var epoch = await CallAsync(token => Backend.BumpAsync(tenant, token), cancellationToken).ConfigureAwait(false);
                Observe(tenant, epoch);
                _pendingBumps.TryRemove(tenant, out _);
                return;
            }
            catch (Exception exception) when (IsBackendFailure(exception, cancellationToken))
            {
                last = exception;
                Circuit.Trip();
                if (attempt < attempts - 1)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        LariDiagnostics.AccessCacheInvalidationFailuresCounter.Add(1);
        LariDiagnostics.AccessCacheFallbackCounter.Add(1, new KeyValuePair<string, object?>("operation", "invalidate"));
        _logger?.LogError(
            last,
            "The access cache could not take an invalidation for tenant {TenantId} ({Reason}); entries of that tenant may be served for at most {Seconds} s.",
            tenant,
            reason,
            Options.L2TtlSeconds + Options.L1TtlSeconds);
        if (!afterWrite && Options.Strict)
        {
            throw new AccessCacheUnavailableException(last!);
        }

        // Remember it: the first lookup after the shared layer answers again bumps the epoch, which kills what survived.
        _pendingBumps[tenant] = 0;
    }

    /// <summary>Retries the invalidations the shared layer could not take, once it answers again. Cheap when nothing is pending.</summary>
    internal async ValueTask FlushPendingAsync(CancellationToken cancellationToken)
    {
        if (_pendingBumps.IsEmpty || Circuit.IsOpen)
        {
            return;
        }

        foreach (var tenant in _pendingBumps.Keys)
        {
            try
            {
                var epoch = await CallAsync(token => Backend.BumpAsync(tenant, token), cancellationToken).ConfigureAwait(false);
                Observe(tenant, epoch);
                _pendingBumps.TryRemove(tenant, out _);
            }
            catch (Exception exception) when (IsBackendFailure(exception, cancellationToken))
            {
                CountFailure("invalidate", exception);
                return;
            }
        }
    }

    internal static void RecordDuration(string source, long startTimestamp)
        => LariDiagnostics.AccessCacheResolveDurationHistogram.Record(
            Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
            new KeyValuePair<string, object?>("source", source));

    internal static void Count(string layer, string outcome)
        => LariDiagnostics.AccessCacheRequestsCounter.Add(
            1,
            new KeyValuePair<string, object?>("layer", layer),
            new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public void Dispose()
    {
        Backend.Invalidated -= OnNotice;
    }
}

/// <summary>What the status page shows of the access cache.</summary>
public sealed record AccessCacheStatus(string Mode, string Circuit, string Feed, int L1Entries, bool Strict, string? Note = null);
