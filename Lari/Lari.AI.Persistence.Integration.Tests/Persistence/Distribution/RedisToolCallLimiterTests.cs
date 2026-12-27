using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Distribution.Redis.RateLimiting;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The Redis tool call limiter against a real Redis: two limiter instances (two replicas) share the per-minute and the concurrency limit of
/// a tool, a released place is free again, the place of a call whose process died lapses, and a tenant or a tool does not use another's
/// limit. Needs Docker or a reachable Redis; skipped otherwise.
/// </summary>
public sealed class RedisToolCallLimiterTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IConnectionMultiplexer Redis
    {
        get
        {
            if (_redis is null)
            {
                Assert.Skip("Redis is not reachable.");
            }

            return _redis!;
        }
    }

    private static string Unique() => "it-" + Guid.NewGuid().ToString("N")[..12];

    private RedisToolCallLimiter Replica(TimeSpan? leaseTtl = null)
        => new(Redis, options: new RedisToolCallLimiterOptions { Timeout = TimeSpan.FromSeconds(5), LeaseTtl = leaseTtl ?? TimeSpan.FromMinutes(5) });

    private static ToolDescriptor Tool(string name, int? concurrency = null, int? perMinute = null)
        => new(name, "d", []) { MaxConcurrency = concurrency, MaxCallsPerMinute = perMinute };

    [Fact]
    public async Task TheConcurrencyLimitHoldsAcrossTwoReplicas_AndAReleasedPlaceIsFreeAgain()
    {
        var tenant = Unique();
        var tool = Tool(Unique(), concurrency: 2);
        var replicaA = Replica();
        var replicaB = Replica();

        var first = await replicaA.TryEnterAsync(tenant, tool, Ct);
        var second = await replicaB.TryEnterAsync(tenant, tool, Ct);
        var third = await replicaA.TryEnterAsync(tenant, tool, Ct);
        var fourth = await replicaB.TryEnterAsync(tenant, tool, Ct);

        Assert.True(first.IsGranted);
        Assert.True(second.IsGranted);
        Assert.False(third.IsGranted);
        Assert.Equal(ToolCallPermit.ConcurrencyReason, third.Reason);
        Assert.False(fourth.IsGranted);

        await second.DisposeAsync();
        Assert.True((await replicaA.TryEnterAsync(tenant, tool, Ct)).IsGranted);
    }

    [Fact]
    public async Task ThePerMinuteLimitHoldsAcrossTwoReplicas()
    {
        var tenant = Unique();
        var tool = Tool(Unique(), perMinute: 3);
        var replicas = new[] { Replica(), Replica() };

        var granted = 0;
        var reasons = new List<string?>();
        for (var call = 0; call < 8; call++)
        {
            var permit = await replicas[call % 2].TryEnterAsync(tenant, tool, Ct);
            if (permit.IsGranted)
            {
                granted++;
                await permit.DisposeAsync();
            }
            else
            {
                reasons.Add(permit.Reason);
            }
        }

        Assert.Equal(3, granted);
        Assert.All(reasons, reason => Assert.Equal(ToolCallPermit.RateReason, reason));
    }

    [Fact]
    public async Task ThePlaceOfACallWhoseProcessDiedLapsesAfterTheLeaseTime()
    {
        var tenant = Unique();
        var tool = Tool(Unique(), concurrency: 1);
        var crashed = Replica(leaseTtl: TimeSpan.FromMilliseconds(400));
        var survivor = Replica();

        Assert.True((await crashed.TryEnterAsync(tenant, tool, Ct)).IsGranted); // never released
        Assert.False((await survivor.TryEnterAsync(tenant, tool, Ct)).IsGranted);

        await Task.Delay(TimeSpan.FromMilliseconds(700), Ct);

        Assert.True((await survivor.TryEnterAsync(tenant, tool, Ct)).IsGranted);
    }

    [Fact]
    public async Task ATenantAndAToolDoNotUseAnotherTenantsOrToolsLimit()
    {
        var tool = Tool(Unique(), concurrency: 1);
        var other = Tool(Unique(), concurrency: 1);
        var replica = Replica();
        var tenant = Unique();

        Assert.True((await replica.TryEnterAsync(tenant, tool, Ct)).IsGranted);

        Assert.True((await replica.TryEnterAsync(Unique(), tool, Ct)).IsGranted);
        Assert.True((await replica.TryEnterAsync(tenant, other, Ct)).IsGranted);
    }

    [Fact]
    public async Task AToolWithoutALimitNeverTouchesRedis()
    {
        var replica = Replica();

        var permit = await replica.TryEnterAsync(Unique(), Tool(Unique()), Ct);

        Assert.True(permit.IsGranted);
    }

    [Fact]
    public async Task WhenRedisDoesNotAnswerTheCallIsJudgedByTheProcessLocalCount()
    {
        // Nothing listens on this port: the connection never completes, so the call is judged locally, per replica.
        var options = ConfigurationOptions.Parse("127.0.0.1:1,connectTimeout=200,abortConnect=false,connectRetry=1");
        await using var dead = await ConnectionMultiplexer.ConnectAsync(options);
        var limiter = new RedisToolCallLimiter(dead, options: new RedisToolCallLimiterOptions { Timeout = TimeSpan.FromMilliseconds(200) });
        var tool = Tool(Unique(), concurrency: 1);
        var tenant = Unique();

        var first = await limiter.TryEnterAsync(tenant, tool, Ct);
        var second = await limiter.TryEnterAsync(tenant, tool, Ct);

        Assert.True(first.IsGranted);
        Assert.False(second.IsGranted);
        Assert.Equal(ToolCallPermit.ConcurrencyReason, second.Reason);
    }
}
