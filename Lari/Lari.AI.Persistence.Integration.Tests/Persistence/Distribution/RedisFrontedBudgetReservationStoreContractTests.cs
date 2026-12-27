using Lari.AI.ContractTests.Billing;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Distribution.Redis.Billing;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="BudgetReservationStoreContractTests"/> suite against the Redis layer over a real Redis (skipped when none is reachable),
/// with an in-memory durable store behind it, and adds the cases that need the real Lua: the mirror, the rebuild after a flush and the fallback when
/// Redis is gone. The second instance is another layer over a second connection and the same durable store (another replica).
/// </summary>
public sealed class RedisFrontedBudgetReservationStoreContractTests : BudgetReservationStoreContractTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly List<IConnectionMultiplexer> _connections = [];
    private InMemoryBudgetReservationStore? _durable;
    private BudgetHoldMirrorQueue? _queue;

    private RedisFrontedBudgetReservationStore NewLayer(IConnectionMultiplexer connection, InMemoryBudgetReservationStore durable, BudgetHoldMirrorQueue queue)
        => new(connection, durable, queue, new RedisBudgetHoldLayerOptions { FlushInterval = TimeSpan.FromMilliseconds(100), StoreTimeout = TimeSpan.FromSeconds(10) });

    protected override async Task<IBudgetReservationStore?> CreateStoreAsync()
    {
        var connection = await IntegrationInfrastructure.TryConnectRedisAsync();
        if (connection is null)
        {
            return null;
        }

        _connections.Add(connection);
        _durable = new InMemoryBudgetReservationStore();
        _queue = new BudgetHoldMirrorQueue();
        return NewLayer(connection, _durable, _queue);
    }

    protected override async Task<IBudgetReservationStore?> CreateSecondInstanceAsync(IBudgetReservationStore first)
    {
        var connection = await IntegrationInfrastructure.TryConnectRedisAsync();
        if (connection is null)
        {
            return null;
        }

        _connections.Add(connection);
        return NewLayer(connection, _durable!, new BudgetHoldMirrorQueue());
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }
    }

    private static BudgetHold Hold(string tenant, decimal amount)
        => new(Guid.NewGuid(), tenant, "user-1", null, BudgetHoldUnit.Tokens, string.Empty, amount, DateTimeOffset.UtcNow.AddMinutes(10));

    private RedisFrontedBudgetReservationStore Layer()
    {
        if (_connections.Count == 0)
        {
            Assert.Skip("Redis is not reachable.");
        }

        return NewLayer(_connections[0], _durable!, _queue!);
    }

    [Fact]
    public async Task MirrorsHoldsAndReleasesWithinTheFlushInterval()
    {
        var layer = Layer();
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var hold = Hold(tenant, 40);
        using var mirror = new BudgetHoldMirrorService(_queue!, _durable!, new RedisBudgetHoldLayerOptions { FlushInterval = TimeSpan.FromMilliseconds(100), StoreTimeout = TimeSpan.FromSeconds(10) });
        await mirror.StartAsync(Ct);
        try
        {
            await layer.TryHoldAsync(hold, [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 40, Ct);
            await WaitAsync(async () => await _durable!.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow, Ct) == 40m);

            await layer.ReleaseAsync(tenant, hold.Id, Ct);
            await WaitAsync(async () => await _durable!.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow, Ct) == 0m);
        }
        finally
        {
            await mirror.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RebuildsFromTheDurableStoreAfterAFlush()
    {
        var layer = Layer();
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        // The durable store knows a hold Redis does not (Redis was restarted: its keys are gone).
        await _durable!.TryHoldAsync(Hold(tenant, 70), [], BudgetHoldMode.Exact, 0, Ct);

        var refused = await layer.TryHoldAsync(Hold(tenant, 40), [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 40, Ct);

        Assert.False(refused.Accepted);
        Assert.Equal(70m, refused.HeldAtDecision);
        // Redis now has the marker and the hold: the sum comes from it.
        Assert.Equal(70m, await layer.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow, Ct));
    }

    [Fact]
    public async Task RedisDown_ServesFromTheDurableStore()
    {
        if (_connections.Count == 0) Assert.Skip("Redis is not reachable.");
        // A connection to a port nobody listens on, that does not abort at start: every call fails and the layer falls back.
        var dead = await ConnectionMultiplexer.ConnectAsync("127.0.0.1:1,abortConnect=false,connectTimeout=200,syncTimeout=200,asyncTimeout=200");
        _connections.Add(dead);
        var tenant = "tenant-" + Guid.NewGuid().ToString("N");
        var layer = NewLayer(dead, _durable!, new BudgetHoldMirrorQueue());

        var first = await layer.TryHoldAsync(Hold(tenant, 60), [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 60, Ct);
        var second = await layer.TryHoldAsync(Hold(tenant, 60), [new BudgetHoldConstraint(null, null, 100)], BudgetHoldMode.Exact, 60, Ct);

        Assert.True(first.Accepted);
        Assert.False(second.Accepted);
        Assert.True(layer.IsDegraded);
        Assert.Equal(60m, await _durable!.SumLiveAsync(tenant, null, null, BudgetHoldUnit.Tokens, "", DateTimeOffset.UtcNow, Ct));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition was not reached in time.");
            await Task.Delay(50, Ct);
        }
    }
}
