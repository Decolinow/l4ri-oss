using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="RunCheckpointStoreContractTests"/> suite
/// against a real MongoDB instance: recovery after a node crash depends on
/// the upsert being a true replace-by-<c>RunId</c> so the latest checkpoint
/// is always what a new node reads, which a mock cannot verify.
/// </summary>
public sealed class MongoRunCheckpointStoreContractTests : RunCheckpointStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRunCheckpointStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_checkpoints"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRunCheckpointStore(_database);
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
