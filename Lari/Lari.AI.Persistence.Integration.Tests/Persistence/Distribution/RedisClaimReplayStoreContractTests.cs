using Lari.AI.ContractTests;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.Claims;
using StackExchange.Redis;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="ClaimReplayStoreContractTests"/> suite against a real Redis instance.</summary>
public sealed class RedisClaimReplayStoreContractTests : ClaimReplayStoreContractTests
{
    private IConnectionMultiplexer? _redis;

    protected override async Task<IClaimReplayStore?> CreateStoreAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        return _redis is null ? null : new RedisClaimReplayStore(_redis);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        // Keys carry a TTL and use random scopes, so nothing is deleted or flushed here.
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }
}
