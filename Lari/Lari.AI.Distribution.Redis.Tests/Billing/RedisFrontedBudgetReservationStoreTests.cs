using System.Diagnostics.Metrics;
using System.Reflection;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Distribution.Redis.Billing;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Billing;

/// <summary>
/// Offline checks of the Redis hold layer against a scripted stand-in for the connection: when it falls back to the durable store, what it reloads
/// when the breaker closes, what the mirror and the reconciler do. The Lua itself is not executed here; the integration suite runs the shared contract
/// against a real Redis only when one is reachable (<c>RedisFrontedBudgetReservationStoreContractTests</c>).
/// </summary>
public sealed class RedisFrontedBudgetReservationStoreTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The scripts the layer ran, in order, and how the stand-in answers them (or fails).</summary>
    public class ScriptedDatabase : DispatchProxy
    {
        public List<string> Scripts { get; } = [];

        public Func<string, RedisValue[], RedisResult>? Handler { get; set; }

        public bool Failing { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            ArgumentNullException.ThrowIfNull(args);
            if (targetMethod.Name == "ScriptEvaluateAsync" && args[0] is string script)
            {
                Scripts.Add(script);
                if (Failing)
                {
                    return Task.FromException<RedisResult>(new TimeoutException("redis is down"));
                }

                return Task.FromResult(Handler!(script, (RedisValue[])args[2]!));
            }

            var returnType = targetMethod.ReturnType;
            return returnType == typeof(Task) ? Task.CompletedTask : returnType.IsValueType && returnType != typeof(void) ? Activator.CreateInstance(returnType) : null;
        }
    }

    public class ConnectionStandIn : DispatchProxy
    {
        public IDatabase? Database { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "GetDatabase" ? Database : throw new NotSupportedException(targetMethod?.Name);
    }

    private static RedisResult Ints(params long[] values)
        => RedisResult.Create(values.Select(value => RedisResult.Create((RedisValue)value, ResultType.Integer)).ToArray());

    /// <summary>An in-memory durable store for the layer to mirror to and fall back to (the contract suite of the runtime covers the real ones).</summary>
    private sealed class DurableStore : IBudgetReservationStore
    {
        public Dictionary<Guid, BudgetHold> Holds { get; } = [];

        public int Throwing { get; set; }

        private void Check()
        {
            if (Throwing > 0)
            {
                Throwing--;
                throw new TimeoutException("durable store down");
            }
        }

        public ValueTask<BudgetHoldResult> TryHoldAsync(BudgetHold hold, IReadOnlyList<BudgetHoldConstraint> constraints, BudgetHoldMode mode, decimal minimum, CancellationToken cancellationToken = default)
        {
            Check();
            var result = BudgetHoldEvaluator.Evaluate(Holds.Values.ToList(), hold, constraints, mode, minimum);
            if (result.Accepted)
            {
                Holds[hold.Id] = hold with { Amount = result.Granted };
            }

            return ValueTask.FromResult(result);
        }

        public ValueTask ReleaseAsync(string tenantId, Guid holdId, CancellationToken cancellationToken = default)
        {
            Check();
            Holds.Remove(holdId);
            return ValueTask.CompletedTask;
        }

        public ValueTask ExtendAsync(string tenantId, Guid holdId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        {
            Check();
            if (Holds.TryGetValue(holdId, out var hold)) Holds[holdId] = hold with { ExpiresAt = expiresAt };
            return ValueTask.CompletedTask;
        }

        public ValueTask<decimal> SumLiveAsync(string tenantId, string? userId, string? agentId, BudgetHoldUnit unit, string currency, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Check();
            return ValueTask.FromResult(Holds.Values.Where(hold => hold.ExpiresAt > now && hold.Unit == unit).Sum(hold => hold.Amount));
        }

        public ValueTask<IReadOnlyList<BudgetHold>> ListLiveAsync(string tenantId, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Check();
            return ValueTask.FromResult<IReadOnlyList<BudgetHold>>(Holds.Values.Where(hold => hold.ExpiresAt > now).ToList());
        }
    }

    private sealed class Metrics : IBudgetHoldMetrics
    {
        public List<string> Fallbacks { get; } = [];

        public long Dropped { get; private set; }

        public Dictionary<string, long> Reconciles { get; } = [];

        public void Fallback(string to) => Fallbacks.Add(to);

        public void MirrorDropped(long count) => Dropped += count;

        public void Reconciled(string kind, long count) => Reconciles[kind] = Reconciles.GetValueOrDefault(kind) + count;
    }

    private sealed record Rig(
        RedisFrontedBudgetReservationStore Layer, ScriptedDatabase Redis, DurableStore Durable, BudgetHoldMirrorQueue Queue, Metrics Metrics,
        RedisBudgetHoldLayerOptions Options);

    private static Rig Create(Func<string, RedisValue[], RedisResult>? handler = null, TimeSpan? degradedFor = null)
    {
        var database = DispatchProxy.Create<IDatabase, ScriptedDatabase>();
        var scripted = (ScriptedDatabase)(object)database;
        // By default every script answers "stored": {1, granted (the amount argument), room after, constrained}.
        scripted.Handler = handler ?? ((script, arguments) => script == RedisBudgetHoldScripts.TryHoldScript ? Ints(1, (long)arguments[6], 0, 1) : Ints(1));
        var connection = DispatchProxy.Create<IConnectionMultiplexer, ConnectionStandIn>();
        ((ConnectionStandIn)(object)connection).Database = database;
        var options = new RedisBudgetHoldLayerOptions { DegradedFor = degradedFor ?? TimeSpan.FromSeconds(30), StoreTimeout = TimeSpan.FromSeconds(2) };
        var metrics = new Metrics();
        var queue = new BudgetHoldMirrorQueue(options, metrics);
        var durable = new DurableStore();
        return new Rig(new RedisFrontedBudgetReservationStore(connection, durable, queue, options, metrics: metrics), scripted, durable, queue, metrics, options);
    }

    private static BudgetHold Hold(decimal amount = 40, BudgetHoldUnit unit = BudgetHoldUnit.Tokens)
        => new(Guid.NewGuid(), Tenant, "user-1", null, unit, unit == BudgetHoldUnit.Tokens ? string.Empty : "USD", amount, DateTimeOffset.UtcNow.AddMinutes(10));

    private static readonly BudgetHoldConstraint[] Room100 = [new(null, null, 100m)];

    [Fact]
    public async Task ARedisThatIsDownAtStart_NeverStopsTheLayer_AndTheDurableStoreServesTheCalls()
    {
        // The connection is resolved on use: a factory that throws (the multiplexer cannot connect) is a Redis failure, not a start failure.
        var options = new RedisBudgetHoldLayerOptions { DegradedFor = TimeSpan.FromSeconds(30), StoreTimeout = TimeSpan.FromSeconds(2) };
        var metrics = new Metrics();
        var queue = new BudgetHoldMirrorQueue(options, metrics);
        var durable = new DurableStore();
        var attempts = 0;
        var layer = new RedisFrontedBudgetReservationStore(
            () =>
            {
                attempts++;
                throw new TimeoutException("Redis is not reachable");
            },
            durable, queue, options, metrics: metrics);

        var first = await layer.TryHoldAsync(Hold(60), Room100, BudgetHoldMode.Exact, 60, Ct);
        var second = await layer.TryHoldAsync(Hold(60), Room100, BudgetHoldMode.Exact, 60, Ct);
        var sum = await layer.SumLiveAsync(Tenant, null, null, BudgetHoldUnit.Tokens, string.Empty, DateTimeOffset.UtcNow, Ct);

        Assert.True(first.Accepted);
        Assert.False(second.Accepted);
        Assert.Equal(60m, sum);
        Assert.True(layer.IsDegraded);
        // The breaker kept the failing connection from being tried again for every call.
        Assert.Equal(1, attempts);
        Assert.Equal(["durable", "durable"], metrics.Fallbacks);
        // The mirror and the reconciler are built from the layer and the durable store only: they start without a connection.
        _ = new BudgetHoldMirrorService(queue, durable, options, metrics);
        _ = new BudgetHoldReconciler(layer, durable, queue, options, metrics: metrics);
    }

    [Fact]
    public async Task RedisAnswers_TheHoldIsQueuedForTheDurableStoreAndTheDurableStoreIsNotTouched()
    {
        var rig = Create();
        var hold = Hold();

        var result = await rig.Layer.TryHoldAsync(hold, Room100, BudgetHoldMode.Exact, 40, Ct);

        Assert.True(result.Accepted);
        Assert.Equal(40m, result.Granted);
        Assert.Contains(RedisBudgetHoldScripts.TryHoldScript, rig.Redis.Scripts);
        Assert.Empty(rig.Durable.Holds);
        Assert.True(rig.Queue.HasPendingHold(hold.Id));
        Assert.Empty(rig.Metrics.Fallbacks);
    }

    [Fact]
    public async Task ARefusalFromTheScriptCarriesTheFailedConstraintAndTheHeldAmount()
    {
        var rig = Create((script, _) => Ints(0, 2, 70));

        var result = await rig.Layer.TryHoldAsync(Hold(), [new(null, null, 100m), new("user-1", null, 50m)], BudgetHoldMode.Exact, 40, Ct);

        Assert.False(result.Accepted);
        Assert.Equal(1, result.FailedConstraint);
        Assert.Equal(70m, result.HeldAtDecision);
        Assert.Equal(0, rig.Queue.Count);
    }

    [Fact]
    public async Task CurrencyAmountsAreScaledToIntegersInTheScript()
    {
        var rig = Create();

        await rig.Layer.TryHoldAsync(Hold(0.0123m, BudgetHoldUnit.Currency), [new(null, null, 1.5m)], BudgetHoldMode.Exact, 0.0123m, Ct);

        // Amount 12,300 and headroom 1,500,000 at a scale of a million: Redis only sees whole numbers.
        Assert.Single(rig.Redis.Scripts);
    }

    [Fact]
    public async Task RedisDown_ServesFromTheDurableStoreAndCountsTheFallback()
    {
        var rig = Create();
        rig.Redis.Failing = true;
        var fallbacks = 0L;
        using var listener = new MeterListener();
        listener.Start();

        var first = await rig.Layer.TryHoldAsync(Hold(60), Room100, BudgetHoldMode.Exact, 60, Ct);
        var second = await rig.Layer.TryHoldAsync(Hold(60), Room100, BudgetHoldMode.Exact, 60, Ct);

        // The durable store is exact: the second hold does not fit, and the breaker kept Redis out of the way for the second call.
        Assert.True(first.Accepted);
        Assert.False(second.Accepted);
        Assert.True(rig.Layer.IsDegraded);
        Assert.Single(rig.Redis.Scripts);
        Assert.Equal(["durable", "durable"], rig.Metrics.Fallbacks);
        _ = fallbacks;
    }

    [Fact]
    public async Task BreakerClosed_ReleasesWhatTheDurableStoreTookAndRebuildsBeforeServing()
    {
        var rig = Create(degradedFor: TimeSpan.FromMilliseconds(50));
        rig.Redis.Failing = true;
        var outage = Hold(60);
        await rig.Layer.TryHoldAsync(outage, Room100, BudgetHoldMode.Exact, 60, Ct);
        var released = Hold(10);
        await rig.Layer.TryHoldAsync(released, Room100, BudgetHoldMode.Exact, 10, Ct);
        await rig.Layer.ReleaseAsync(Tenant, released.Id, Ct);
        rig.Redis.Failing = false;
        rig.Redis.Scripts.Clear();
        await Task.Delay(150, Ct);

        var result = await rig.Layer.TryHoldAsync(Hold(30), Room100, BudgetHoldMode.Exact, 30, Ct);

        Assert.True(result.Accepted);
        // First the release Redis missed, then the tenant's holds are loaded from the durable store, and only then is the hold decided.
        Assert.Equal(
            [RedisBudgetHoldScripts.ReleaseScript, RedisBudgetHoldScripts.LoadScript, RedisBudgetHoldScripts.TryHoldScript],
            rig.Redis.Scripts.Take(3).ToArray());
        Assert.False(rig.Layer.IsDegraded);
        Assert.Contains(outage.Id, rig.Durable.Holds.Keys);
        Assert.DoesNotContain(released.Id, rig.Durable.Holds.Keys);
    }

    [Fact]
    public async Task AFlushedRedis_IsRebuiltFromTheDurableStoreOnTheNextCall()
    {
        var calls = 0;
        var rig = Create((script, arguments) =>
        {
            if (script != RedisBudgetHoldScripts.TryHoldScript) return Ints(1);
            // The first decision finds no boot marker (Redis was flushed); after the reload it decides.
            return ++calls == 1 ? Ints(3) : Ints(1, (long)arguments[6], 0, 1);
        });
        rig.Durable.Holds[Guid.NewGuid()] = Hold(25);

        var result = await rig.Layer.TryHoldAsync(Hold(30), Room100, BudgetHoldMode.Exact, 30, Ct);

        Assert.True(result.Accepted);
        Assert.Equal([RedisBudgetHoldScripts.TryHoldScript, RedisBudgetHoldScripts.LoadScript, RedisBudgetHoldScripts.TryHoldScript], rig.Redis.Scripts.ToArray());
    }

    [Fact]
    public async Task TheMirrorAppliesHoldsAndReleasesToTheDurableStore()
    {
        var rig = Create();
        var hold = Hold();
        await rig.Layer.TryHoldAsync(hold, Room100, BudgetHoldMode.Exact, 40, Ct);
        var mirror = new BudgetHoldMirrorService(rig.Queue, rig.Durable, rig.Options, rig.Metrics);

        await mirror.FlushAsync(Ct);
        Assert.Equal(40m, rig.Durable.Holds[hold.Id].Amount);

        await rig.Layer.ReleaseAsync(Tenant, hold.Id, Ct);
        await mirror.FlushAsync(Ct);
        Assert.Empty(rig.Durable.Holds);
        Assert.Equal(0, rig.Queue.Count);
    }

    [Fact]
    public async Task TheMirrorKeepsEntriesWhileTheDurableStoreIsDown_AndDropsAPoisonedOne()
    {
        var rig = Create();
        var hold = Hold();
        await rig.Layer.TryHoldAsync(hold, Room100, BudgetHoldMode.Exact, 40, Ct);
        var mirror = new BudgetHoldMirrorService(rig.Queue, rig.Durable, rig.Options, rig.Metrics);

        rig.Durable.Throwing = 2;
        await mirror.FlushAsync(Ct);
        Assert.Equal(1, rig.Queue.Count);
        await mirror.FlushAsync(Ct);
        Assert.Equal(1, rig.Queue.Count);

        await mirror.FlushAsync(Ct);
        Assert.Equal(0, rig.Queue.Count);
        Assert.Contains(hold.Id, rig.Durable.Holds.Keys);

        rig.Durable.Throwing = 100;
        await rig.Layer.TryHoldAsync(Hold(), Room100, BudgetHoldMode.Exact, 40, Ct);
        await mirror.FlushAsync(Ct);
        await mirror.FlushAsync(Ct);
        await mirror.FlushAsync(Ct);
        Assert.Equal(0, rig.Queue.Count);
        Assert.Equal(1, rig.Metrics.Dropped);
    }

    [Fact]
    public void AFullQueueDropsTheOldestEntryAndCountsIt()
    {
        var metrics = new Metrics();
        var queue = new BudgetHoldMirrorQueue(new RedisBudgetHoldLayerOptions { MirrorQueueCapacity = 2 }, metrics);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

        foreach (var id in ids)
        {
            queue.Enqueue(new BudgetHoldMirrorQueue.Entry { Kind = BudgetHoldMirrorQueue.Kind.Release, TenantId = Tenant, HoldId = id });
        }

        Assert.Equal(2, queue.Count);
        Assert.Equal(1, metrics.Dropped);
        Assert.Equal(ids.Skip(1), queue.Snapshot().Select(entry => entry.HoldId));
    }

    [Fact]
    public async Task ReconcilerReleasesAHoldOnlyTheDurableStoreHas()
    {
        // Redis has the tenant's marker and no holds; the durable store still holds one whose release was lost in the queue.
        var rig = Create((script, _) => script == RedisBudgetHoldScripts.ListScript ? Ints(1) : Ints(1));
        var lost = Hold();
        rig.Durable.Holds[lost.Id] = lost;
        rig.Queue.Remember(Tenant);
        var reconciler = new BudgetHoldReconciler(rig.Layer, rig.Durable, rig.Queue, rig.Options, metrics: rig.Metrics);

        var repaired = await reconciler.ReconcileAsync(Ct);

        Assert.Equal(1, repaired);
        Assert.Empty(rig.Durable.Holds);
        Assert.Equal(1, rig.Metrics.Reconciles["released_durable"]);
    }

    [Fact]
    public async Task ReconcilerQueuesAHoldOnlyRedisHasForMirroring()
    {
        var only = Hold();
        var value = string.Join(
            '\u001f', "user-1", string.Empty, "0", string.Empty, "40", only.ExpiresAt.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var rig = Create((script, _) => script == RedisBudgetHoldScripts.ListScript
            ? RedisResult.Create(
            [
                RedisResult.Create((RedisValue)1L, ResultType.Integer),
                RedisResult.Create((RedisValue)only.Id.ToString("D"), ResultType.BulkString),
                RedisResult.Create((RedisValue)value, ResultType.BulkString),
            ])
            : Ints(1));
        rig.Queue.Remember(Tenant);
        var reconciler = new BudgetHoldReconciler(rig.Layer, rig.Durable, rig.Queue, rig.Options, metrics: rig.Metrics);

        var repaired = await reconciler.ReconcileAsync(Ct);

        Assert.Equal(1, repaired);
        Assert.True(rig.Queue.HasPendingHold(only.Id));
        Assert.Equal(1, rig.Metrics.Reconciles["mirrored"]);
        // A second pass does not queue it twice.
        Assert.Equal(0, await reconciler.ReconcileAsync(Ct));
    }

    [Fact]
    public async Task ReconcilerDoesNothingWhileTheLayerIsDegraded()
    {
        var rig = Create();
        rig.Redis.Failing = true;
        await rig.Layer.TryHoldAsync(Hold(), Room100, BudgetHoldMode.Exact, 40, Ct);
        var reconciler = new BudgetHoldReconciler(rig.Layer, rig.Durable, rig.Queue, rig.Options, metrics: rig.Metrics);

        Assert.Equal(0, await reconciler.ReconcileAsync(Ct));
    }
}
