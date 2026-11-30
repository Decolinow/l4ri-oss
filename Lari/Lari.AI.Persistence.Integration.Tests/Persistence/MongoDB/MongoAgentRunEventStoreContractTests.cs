using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared AgentRunEventStoreContractTests suite against a real
/// MongoDB instance -- ordering/afterSequence/session-scoped queries all
/// depend on the indexes MigrateAsync creates, which a mock cannot verify.
/// </summary>
public sealed class MongoAgentRunEventStoreContractTests : AgentRunEventStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IAgentRunEventStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_events"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoAgentRunEventStore(_database);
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
