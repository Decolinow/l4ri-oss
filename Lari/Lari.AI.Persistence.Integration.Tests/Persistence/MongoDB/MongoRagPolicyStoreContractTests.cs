using Lari.AI.ContractTests;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RagPolicyStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoRagPolicyStoreContractTests : RagPolicyStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IRagPolicyStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_policy"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoRagPolicyStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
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
