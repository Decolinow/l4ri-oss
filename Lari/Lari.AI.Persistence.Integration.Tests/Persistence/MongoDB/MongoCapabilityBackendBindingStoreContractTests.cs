using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Modules;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Validates <see cref="CapabilityBackendBindingStoreContractTests"/> against
/// the MongoDB adapter (Phase 6, the distribution contract
/// §3.4) — skips when Mongo isn't reachable, same pattern as
/// <see cref="MongoModuleConfigStoreContractTests"/>.
/// </summary>
public sealed class MongoCapabilityBackendBindingStoreContractTests : CapabilityBackendBindingStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ICapabilityBackendBindingStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_backend_bindings"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoCapabilityBackendBindingStore(_database);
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
