using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using StackExchange.Redis;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared fencing-token contract of the lock service against a real Redis (the epoch counter and the lease are
/// created by one Lua script, which only a server can run). Needs <c>LARI_TEST_REDIS</c>; without it the tests skip.
/// </summary>
public sealed class RedisDistributedLockFencingContractTests : DistributedLockFencingContractTests
{
    private IConnectionMultiplexer? _redis;

    protected override async Task<IDistributedLockService?> CreateLockServiceAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        return _redis is null ? null : new RedisDistributedLockService(_redis);
    }

    protected override async ValueTask DisposeLockServiceAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }
}

/// <summary>
/// Runs the shared fenced-publication contract against a real Redis (one Lua script checks the stored token and appends to the
/// two streams). Needs <c>LARI_TEST_REDIS</c>; without it the tests skip.
/// </summary>
public sealed class RedisRunEventBusFencingContractTests : RunEventBusFencingContractTests
{
    private IConnectionMultiplexer? _redis;

    protected override async Task<IRunEventBus?> CreateBusAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        return _redis is null ? null : new RedisRunEventBus(_redis);
    }

    protected override async ValueTask DisposeBusAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }
}
