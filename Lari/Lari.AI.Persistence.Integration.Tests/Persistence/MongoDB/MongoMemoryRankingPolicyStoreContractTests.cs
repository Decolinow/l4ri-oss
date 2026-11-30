using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="MemoryRankingPolicyStoreContractTests"/> suite
/// against a real MongoDB instance.
/// </summary>
public sealed class MongoMemoryRankingPolicyStoreContractTests : MemoryRankingPolicyStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IMemoryRankingPolicyStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_mem_ranking"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoMemoryRankingPolicyStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
