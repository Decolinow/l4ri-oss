using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>
/// The Redis layer in front of the durable hold store: it keeps the per-call hold and release off the database. While Redis is healthy it is
/// authoritative for the live holds (one Lua script per hold: expire, sum per constraint, check, store); each accepted hold and each release is queued
/// for the durable store, which stays the recovery record and the fallback (<see cref="BudgetHoldMirrorService"/>, <see cref="BudgetHoldReconciler"/>).
/// When a Redis call fails or exceeds the deadline the layer is <c>Degraded</c> for a few seconds (a circuit breaker) and the call is served by the
/// durable store directly (exact, slower, counted as <c>lari.budget.holds.fallback{to="durable"}</c>); when the breaker closes, each tenant's holds are
/// reloaded from the durable store before Redis serves it again. A Redis that lost its data (no boot marker) is rebuilt the same way. Redis here holds
/// nothing but a recoverable copy: it is a cache of holds that lapse by themselves.
/// </summary>
public sealed class RedisFrontedBudgetReservationStore : IBudgetReservationStore
{
    private const char Separator = '\u001f';
    private const long CurrencyScale = 1_000_000;

    private readonly Func<IConnectionMultiplexer> _redis;
    private readonly IBudgetReservationStore _durable;
    private readonly IDistributedLockService? _locks;
    private readonly BudgetHoldMirrorQueue _queue;
    private readonly RedisBudgetHoldLayerOptions _options;
    private readonly IBudgetHoldMetrics _metrics;
    private readonly ILogger? _logger;
    private readonly TimeProvider _clock;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _tenantEpochs = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Tenant, Guid Id)> _missedReleases = new();
    private long _degradedUntil;
    private int _wasDegraded;
    private int _epoch;

    /// <summary>Creates the layer over an already built connection.</summary>
    /// <param name="redis">The Redis connection; a null value throws <see cref="ArgumentNullException"/> when it is first used.</param>
    /// <param name="durable">The durable hold store that serves calls while Redis is degraded and is the recovery record.</param>
    /// <param name="queue">The queue that mirrors accepted holds, releases and extensions to the durable store.</param>
    /// <param name="options">Timeouts, limits and the degraded window; the defaults when <see langword="null"/>.</param>
    /// <param name="locks">Lock service used by the layer; none when <see langword="null"/>.</param>
    /// <param name="metrics">Counts fallbacks; no metrics when <see langword="null"/>.</param>
    /// <param name="logger">Receives a warning when a Redis call fails; no logging when <see langword="null"/>.</param>
    /// <param name="clock">Time source; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public RedisFrontedBudgetReservationStore(
        IConnectionMultiplexer redis,
        IBudgetReservationStore durable,
        BudgetHoldMirrorQueue queue,
        RedisBudgetHoldLayerOptions? options = null,
        IDistributedLockService? locks = null,
        IBudgetHoldMetrics? metrics = null,
        ILogger<RedisFrontedBudgetReservationStore>? logger = null,
        TimeProvider? clock = null)
        : this(
            () => redis ?? throw new ArgumentNullException(nameof(redis)), durable, queue, options, locks, metrics, logger, clock)
    {
    }

    /// <summary>
    /// The connection is resolved on use, inside the guarded call: a Redis that is down when the host starts (the connection is opened when it is
    /// first built) must not stop the start or the first model call, which the durable store serves (same rule as the failed-login counter).
    /// </summary>
    public RedisFrontedBudgetReservationStore(
        Func<IConnectionMultiplexer> redis,
        IBudgetReservationStore durable,
        BudgetHoldMirrorQueue queue,
        RedisBudgetHoldLayerOptions? options = null,
        IDistributedLockService? locks = null,
        IBudgetHoldMetrics? metrics = null,
        ILogger<RedisFrontedBudgetReservationStore>? logger = null,
        TimeProvider? clock = null)
    {
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _durable = durable ?? throw new ArgumentNullException(nameof(durable));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _options = options ?? new RedisBudgetHoldLayerOptions();
        _locks = locks;
        _metrics = metrics ?? IBudgetHoldMetrics.None;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>True while the circuit breaker keeps Redis out of the path.</summary>
    public bool IsDegraded => Environment.TickCount64 < Interlocked.Read(ref _degradedUntil);

    private static RedisKey[] Keys(string tenant)
        => [$"lari:budget:{{{tenant}}}:exp", $"lari:budget:{{{tenant}}}:data", $"lari:budget:{{{tenant}}}:boot"];

    private static long Scale(BudgetHoldUnit unit) => unit == BudgetHoldUnit.Tokens ? 1 : CurrencyScale;

    private static long Ms(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    private static bool IsRedisFailure(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested && exception is RedisException or TimeoutException;

    private void MarkDegraded()
    {
        Interlocked.Exchange(ref _degradedUntil, Environment.TickCount64 + (long)_options.DegradedFor.TotalMilliseconds);
        Interlocked.Exchange(ref _wasDegraded, 1);
    }

    /// <summary>One bounded Redis call; a failure or a missed deadline opens the breaker and is rethrown for the caller to fall back.</summary>
    private async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            // On the thread pool: resolving or opening the connection can block, and the deadline must still apply.
            return await Task.Run(call, CancellationToken.None).WaitAsync(_options.StoreTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            MarkDegraded();
            _logger?.LogWarning(exception, "A Redis budget hold call failed; the durable hold store serves the calls for {Seconds} seconds.", _options.DegradedFor.TotalSeconds);
            throw;
        }
    }

    /// <summary>After the breaker closed: the releases the durable store took meanwhile reach Redis, and every tenant reloads before it is served again.</summary>
    private async Task OnClosedAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _wasDegraded, 0) == 0)
        {
            return;
        }

        Interlocked.Increment(ref _epoch);
        while (_missedReleases.TryDequeue(out var missed))
        {
            var keys = Keys(missed.Tenant);
            await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.ReleaseScript, [keys[0], keys[1]], [(RedisValue)missed.Id.ToString("D")]),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureLoadedAsync(string tenant, CancellationToken cancellationToken)
    {
        var epoch = Volatile.Read(ref _epoch);
        if (_tenantEpochs.TryGetValue(tenant, out var seen))
        {
            if (seen == epoch)
            {
                return;
            }
        }
        else if (epoch == 0)
        {
            // The first use of a tenant: the boot marker decides whether Redis needs loading.
            _tenantEpochs[tenant] = epoch;
            return;
        }

        await RebuildAsync(tenant, cancellationToken).ConfigureAwait(false);
        _tenantEpochs[tenant] = epoch;
    }

    /// <summary>Loads the tenant's live holds from the durable store into Redis (idempotent) and sets its boot marker. One replica at a time.</summary>
    internal async Task RebuildAsync(string tenant, CancellationToken cancellationToken)
    {
        IDistributedLockHandle? handle = null;
        if (_locks is not null)
        {
            handle = await _locks.AcquireLockAsync($"budget-hold-rebuild:{tenant}", TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            if (handle is null)
            {
                // Another replica is loading it; give it a moment and let the boot marker decide.
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        try
        {
            var now = _clock.GetUtcNow();
            var holds = await _durable.ListLiveAsync(tenant, now, cancellationToken).ConfigureAwait(false);
            var arguments = new List<RedisValue>
            {
                Ms(now),
                (long)_options.KeyGrace.TotalSeconds,
                holds.Count,
            };
            foreach (var hold in holds)
            {
                arguments.Add(hold.Id.ToString("D"));
                arguments.Add(Encode(hold, Ms(hold.ExpiresAt)));
                arguments.Add(Ms(hold.ExpiresAt));
            }

            var keys = Keys(tenant);
            await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.LoadScript, keys, arguments.ToArray()),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string Encode(BudgetHold hold, long expiresMs)
        => string.Join(
            Separator,
            hold.UserId ?? string.Empty,
            hold.AgentId ?? string.Empty,
            ((int)hold.Unit).ToString(CultureInfo.InvariantCulture),
            BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency),
            ((long)Math.Ceiling(hold.Amount * Scale(hold.Unit))).ToString(CultureInfo.InvariantCulture),
            expiresMs.ToString(CultureInfo.InvariantCulture));

    private static BudgetHold Decode(string tenant, string id, string value)
    {
        var fields = value.Split(Separator);
        var unit = (BudgetHoldUnit)int.Parse(fields[2], CultureInfo.InvariantCulture);
        return new BudgetHold(
            Guid.Parse(id),
            tenant,
            fields[0].Length == 0 ? null : fields[0],
            fields[1].Length == 0 ? null : fields[1],
            unit,
            fields[3],
            long.Parse(fields[4], CultureInfo.InvariantCulture) / (decimal)Scale(unit),
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(fields[5], CultureInfo.InvariantCulture)));
    }

    /// <inheritdoc/>
    /// <remarks>While Redis is healthy one Lua script expires, sums, checks and stores the hold, and the accepted hold is queued for the durable store. Throws <see cref="LariException"/> (<c>BudgetExceeded</c>) when the tenant has reached the maximum number of live holds. When the breaker is open, or a Redis call fails or exceeds the deadline, the durable store decides the call instead.</remarks>
    public async ValueTask<BudgetHoldResult> TryHoldAsync(
        BudgetHold hold,
        IReadOnlyList<BudgetHoldConstraint> constraints,
        BudgetHoldMode mode,
        decimal minimum,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        ArgumentNullException.ThrowIfNull(constraints);
        var normalized = hold with { Currency = BudgetHoldEvaluator.NormalizeCurrency(hold.Unit, hold.Currency) };
        _queue.Remember(normalized.TenantId);
        if (IsDegraded)
        {
            return await FallbackHoldAsync(normalized, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await OnClosedAsync(cancellationToken).ConfigureAwait(false);
            await EnsureLoadedAsync(normalized.TenantId, cancellationToken).ConfigureAwait(false);
            var reply = await RunHoldAsync(normalized, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
            if ((long)reply[0] == 3)
            {
                // Redis lost the tenant's holds (a restart or a flush): reload them from the durable store, then decide.
                await RebuildAsync(normalized.TenantId, cancellationToken).ConfigureAwait(false);
                reply = await RunHoldAsync(normalized, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
            }

            switch ((long)reply[0])
            {
                case 1:
                    var granted = (decimal)(long)reply[1] / Scale(normalized.Unit);
                    _queue.Enqueue(new BudgetHoldMirrorQueue.Entry
                    {
                        Kind = BudgetHoldMirrorQueue.Kind.Hold,
                        TenantId = normalized.TenantId,
                        HoldId = normalized.Id,
                        Hold = normalized with { Amount = granted },
                    });
                    return new BudgetHoldResult(true, granted, null, 0m)
                    {
                        RoomAfter = (long)reply[3] == 1 ? (decimal)(long)reply[2] / Scale(normalized.Unit) : null,
                    };
                case 2:
                    throw new LariException(
                        LariErrorCategory.BudgetExceeded,
                        $"Too many model calls are in flight for this tenant ({_options.MaxPerTenant} holds); the call is not sent. Try again when running calls finish.");
                case 0:
                    return new BudgetHoldResult(false, 0m, (int)(long)reply[1] - 1, (decimal)(long)reply[2] / Scale(normalized.Unit));
                default:
                    // Redis still has no boot marker after the reload (another replica is loading it): the durable store decides this call.
                    return await FallbackHoldAsync(normalized, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            MarkDegraded();
            return await FallbackHoldAsync(normalized, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<RedisResult[]> RunHoldAsync(
        BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken)
    {
        var scale = Scale(hold.Unit);
        var arguments = new List<RedisValue>
        {
            Ms(_clock.GetUtcNow()),
            hold.Id.ToString("D"),
            hold.UserId ?? string.Empty,
            hold.AgentId ?? string.Empty,
            ((int)hold.Unit).ToString(CultureInfo.InvariantCulture),
            hold.Currency,
            (long)Math.Ceiling(hold.Amount * scale),
            Ms(hold.ExpiresAt),
            mode == BudgetHoldMode.Exact ? 0 : 1,
            (long)Math.Ceiling(minimum * scale),
            _options.MaxPerTenant,
            (long)_options.KeyGrace.TotalSeconds,
            constraints.Count,
        };
        foreach (var constraint in constraints)
        {
            arguments.Add(constraint.UserId is null ? 0 : 1);
            arguments.Add(constraint.UserId ?? string.Empty);
            arguments.Add(constraint.AgentId is null ? 0 : 1);
            arguments.Add(constraint.AgentId ?? string.Empty);
            arguments.Add((long)Math.Floor(constraint.Headroom * scale));
        }

        var keys = Keys(hold.TenantId);
        var result = await CallAsync(
            async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.TryHoldScript, keys, arguments.ToArray()),
            cancellationToken).ConfigureAwait(false);
        return (RedisResult[])result!;
    }

    private async ValueTask<BudgetHoldResult> FallbackHoldAsync(
        BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken)
    {
        _metrics.Fallback("durable");
        return await _durable.TryHoldAsync(hold, constraints, mode, minimum, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Releases the hold in Redis and queues the release for the durable store. While degraded, or when Redis fails, the durable store takes the release at once and the release is replayed to Redis when the breaker closes.</remarks>
    public async ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
    {
        if (IsDegraded)
        {
            // The durable store takes the release now; Redis gets it when the breaker closes, so a hold it still has is not resurrected.
            _missedReleases.Enqueue((tenantId, holdId));
            await _durable.ReleaseAsync(tenantId, holdId, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var keys = Keys(tenantId);
            await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.ReleaseScript, [keys[0], keys[1]], [(RedisValue)holdId.ToString("D")]),
                cancellationToken).ConfigureAwait(false);
            _queue.Enqueue(new BudgetHoldMirrorQueue.Entry { Kind = BudgetHoldMirrorQueue.Kind.Release, TenantId = tenantId, HoldId = holdId });
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            _missedReleases.Enqueue((tenantId, holdId));
            await _durable.ReleaseAsync(tenantId, holdId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Extends the hold in Redis and queues the extension; the durable store takes it directly while degraded or when Redis fails.</remarks>
    public async ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        if (IsDegraded)
        {
            await _durable.ExtendAsync(tenantId, holdId, expiresAt, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            var keys = Keys(tenantId);
            await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(
                    RedisBudgetHoldScripts.ExtendScript, keys,
                    [(RedisValue)holdId.ToString("D"), Ms(expiresAt), (long)_options.KeyGrace.TotalSeconds, Ms(_clock.GetUtcNow())]),
                cancellationToken).ConfigureAwait(false);
            _queue.Enqueue(new BudgetHoldMirrorQueue.Entry
            {
                Kind = BudgetHoldMirrorQueue.Kind.Extend, TenantId = tenantId, HoldId = holdId, ExpiresAt = expiresAt,
            });
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            await _durable.ExtendAsync(tenantId, holdId, expiresAt, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Sums in Redis (rebuilding the tenant from the durable store when Redis has lost it); the durable store answers while degraded or when Redis fails.</remarks>
    public async ValueTask<decimal> SumLiveAsync(
        string tenantId,
        string? userId,
        string? agentId,
        BudgetHoldUnit unit,
        string currency,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalized = BudgetHoldEvaluator.NormalizeCurrency(unit, currency);
        if (IsDegraded)
        {
            return await _durable.SumLiveAsync(tenantId, userId, agentId, unit, normalized, now, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await OnClosedAsync(cancellationToken).ConfigureAwait(false);
            await EnsureLoadedAsync(tenantId, cancellationToken).ConfigureAwait(false);
            var keys = Keys(tenantId);
            RedisValue[] arguments =
            [
                Ms(now), userId is null ? 0 : 1, userId ?? string.Empty, agentId is null ? 0 : 1, agentId ?? string.Empty,
                ((int)unit).ToString(CultureInfo.InvariantCulture), normalized,
            ];
            var total = (long)await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.SumScript, keys, arguments),
                cancellationToken).ConfigureAwait(false);
            if (total >= 0)
            {
                return (decimal)total / Scale(unit);
            }

            await RebuildAsync(tenantId, cancellationToken).ConfigureAwait(false);
            total = (long)await CallAsync(
                async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.SumScript, keys, arguments),
                cancellationToken).ConfigureAwait(false);
            return total >= 0
                ? (decimal)total / Scale(unit)
                : await _durable.SumLiveAsync(tenantId, userId, agentId, unit, normalized, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            return await _durable.SumLiveAsync(tenantId, userId, agentId, unit, normalized, now, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Lists from Redis, or from the durable store while degraded, when Redis has no data for the tenant, or when Redis fails.</remarks>
    public async ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (IsDegraded)
        {
            return await _durable.ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await ListRedisAsync(tenantId, now, cancellationToken).ConfigureAwait(false)
                ?? await _durable.ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsRedisFailure(exception, cancellationToken))
        {
            return await _durable.ListLiveAsync(tenantId, now, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The live holds Redis has for the tenant, or <c>null</c> when it has no boot marker for it. Throws when Redis fails (no fallback): the reconciler's view.</summary>
    internal async Task<IReadOnlyList<BudgetHold>?> ListRedisAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var keys = Keys(tenantId);
        var reply = (RedisResult[])(await CallAsync(
            async () => await _redis().GetDatabase().ScriptEvaluateAsync(RedisBudgetHoldScripts.ListScript, keys, [(RedisValue)Ms(now)]),
            cancellationToken).ConfigureAwait(false))!;
        if ((long)reply[0] == 0)
        {
            return null;
        }

        var holds = new List<BudgetHold>();
        for (var index = 1; index + 1 < reply.Length; index += 2)
        {
            holds.Add(Decode(tenantId, (string)reply[index]!, (string)reply[index + 1]!));
        }

        return holds;
    }
}
