using Lari.AI.ContractTests;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.MongoDB.Agents;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="AgentOverrideStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoAgentOverrideStoreContractTests : AgentOverrideStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IAgentOverrideStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_agent_override"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoAgentOverrideStore(_database);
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
