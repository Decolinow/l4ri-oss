using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using StackExchange.Redis;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="LoginAttemptStoreContractTests"/> suite against a real Redis instance.</summary>
public sealed class RedisLoginAttemptStoreContractTests : LoginAttemptStoreContractTests
{
    private IConnectionMultiplexer? _redis;

    protected override async Task<ILoginAttemptStore?> CreateStoreAsync(TimeProvider clock, TimeSpan entryLifetime)
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        return _redis is null ? null : new RedisLoginAttemptStore(_redis, clock, entryLifetime);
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
            await foreach (var key in server.KeysAsync(pattern: "lari:auth:login-attempts:*"))
            {
                await database.KeyDeleteAsync(key);
            }
        }

        await _redis.DisposeAsync();
    }
}
