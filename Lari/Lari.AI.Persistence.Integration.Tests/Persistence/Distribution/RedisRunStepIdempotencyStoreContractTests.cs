using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Runs;
using StackExchange.Redis;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RunStepIdempotencyStoreContractTests"/> suite against a real Redis instance.</summary>
public sealed class RedisRunStepIdempotencyStoreContractTests : RunStepIdempotencyStoreContractTests
{
    private IConnectionMultiplexer? _redis;

    protected override async Task<IRunStepIdempotencyStore?> CreateStoreAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        return _redis is null ? null : new RedisRunStepIdempotencyStore(_redis, beginLease: TestBeginLease);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_redis is null) return;
        var database = _redis.GetDatabase();
        foreach (var endpoint in _redis.GetEndPoints())
        {
            var server = _redis.GetServer(endpoint);
            if (server.IsReplica) continue;
            // Delete only this store's keys by prefix; never flush the database.
            await foreach (var key in server.KeysAsync(pattern: "lari:run-step:*"))
            {
                await database.KeyDeleteAsync(key);
            }
        }

        await _redis.DisposeAsync();
    }
}
