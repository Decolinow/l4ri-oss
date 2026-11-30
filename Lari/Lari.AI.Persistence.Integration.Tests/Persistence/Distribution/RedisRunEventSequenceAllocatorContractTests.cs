using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Runs;
using StackExchange.Redis;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RunEventSequenceAllocatorContractTests"/> suite against a real Redis instance (two allocators, two connections).</summary>
public sealed class RedisRunEventSequenceAllocatorContractTests : RunEventSequenceAllocatorContractTests
{
    private IConnectionMultiplexer? _firstConnection;
    private IConnectionMultiplexer? _secondConnection;

    protected override async Task<(IRunEventSequenceAllocator First, IRunEventSequenceAllocator Second)?> CreateAllocatorsAsync()
    {
        _firstConnection = await IntegrationInfrastructure.TryConnectRedisAsync();
        _secondConnection = await IntegrationInfrastructure.TryConnectRedisAsync();
        if (_firstConnection is null || _secondConnection is null)
        {
            return null;
        }

        return (new RedisRunEventSequenceAllocator(_firstConnection), new RedisRunEventSequenceAllocator(_secondConnection));
    }

    protected override async ValueTask DisposeAllocatorsAsync()
    {
        // The keys are per run id (a fresh Guid each test) and expire after a day: nothing to clean up by prefix.
        if (_firstConnection is not null) await _firstConnection.DisposeAsync();
        if (_secondConnection is not null) await _secondConnection.DisposeAsync();
    }
}
