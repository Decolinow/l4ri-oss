using Lari.AI.ContractTests;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="GenerationUsageStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoGenerationUsageStoreContractTests : GenerationUsageStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IGenerationUsageStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_genusage"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoGenerationUsageStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    [Fact]
    public async Task ARowStoredWithIntegerUnitsIsReadBack()
    {
        var store = await CreateStoreAsync();
        if (store is null || _database is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        var tenant = $"tenant-genusage-{Guid.NewGuid():N}";
        await store.RecordAsync(
            new GenerationUsageRecord(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", "p", 1, 2m, 2m)),
            TestContext.Current.CancellationToken);

        // Rows written before units became fractional hold a BSON integer.
        var raw = _database.GetCollection<BsonDocument>("lari_generation_usage");
        await raw.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("TenantId", tenant),
            Builders<BsonDocument>.Update.Set("LineItem.Units", new BsonInt32(3)),
            cancellationToken: TestContext.Current.CancellationToken);

        var rows = await store.ListAsync(tenant, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3m, Assert.Single(rows).LineItem.Units);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
