using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="RunStepIdempotencyStoreContractTests"/> suite
/// against a real MongoDB instance: dedup of a step retried by a second node
/// depends on the unique index on <c>(RunId, StepType, StepKey)</c> rejecting
/// the duplicate insert, which a mock cannot verify.
/// </summary>
public sealed class MongoRunStepIdempotencyStoreContractTests : RunStepIdempotencyStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRunStepIdempotencyStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_idempotency"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRunStepIdempotencyStore(_database, TestBeginLease);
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
