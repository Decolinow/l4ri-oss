using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RunArtifactStoreContractTests"/> suite against a real MongoDB instance (the unique index makes a repeated record harmless).</summary>
public sealed class MongoRunArtifactStoreContractTests : RunArtifactStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRunArtifactStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_artifacts"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRunArtifactStore(_database);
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
