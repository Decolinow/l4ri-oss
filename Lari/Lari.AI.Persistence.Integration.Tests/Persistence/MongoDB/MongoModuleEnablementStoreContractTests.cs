using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Modules;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Retroactive gap-fill: the
/// shared <see cref="ModuleEnablementStoreContractTests"/> suite existed but
/// had no Mongo subclass â€” only <c>InMemoryModuleEnablementStoreContractTests</c>
/// exercised it. Needed as the baseline N4 compares the new Postgres
/// adapter against.
/// </summary>
public sealed class MongoModuleEnablementStoreContractTests : ModuleEnablementStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IModuleEnablementStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_moduleenablement"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoModuleEnablementStore(_database);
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
