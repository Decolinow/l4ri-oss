using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="MemoryPolicyStoreContractTests"/> suite against
/// a real MongoDB instance.
/// </summary>
public sealed class MongoMemoryPolicyStoreContractTests : MemoryPolicyStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IMemoryPolicyStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_policy"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoMemoryPolicyStore(_database);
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

/// <summary>
/// Runs the shared <see cref="MemoryAuditStoreContractTests"/> suite against
/// a real MongoDB instance.
/// </summary>
public sealed class MongoMemoryAuditStoreContractTests : MemoryAuditStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IMemoryAuditStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_audit"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoMemoryAuditStore(_database);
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
