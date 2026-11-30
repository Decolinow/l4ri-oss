using Lari.AI.ContractTests;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="EmbeddingPricingOverrideStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoEmbeddingPricingOverrideStoreContractTests : EmbeddingPricingOverrideStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IEmbeddingPricingOverrideStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_pricing_override_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoEmbeddingPricingOverrideStore(_database);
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
