using Lari.AI.ContractTests.Integrations;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="IntegrationCatalogStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoIntegrationCatalogStoreContractTests : IntegrationCatalogStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IIntegrationCatalogStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_integration_catalog"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoIntegrationCatalogStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    [Fact]
    public async Task Migration_ReplacesTheGlobalExposedNameIndexWithATenantScopedOne()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var ct = TestContext.Current.CancellationToken;
        var tools = _database!.GetCollection<BsonDocument>("api_tools");
        // The index an earlier version created: unique on the exposed name alone.
        await tools.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("ExposedName"),
                new CreateIndexOptions { Unique = true, Name = "ExposedName_1" }),
            cancellationToken: ct);

        await new MongoIntegrationCatalogStore(_database).MigrateAsync(ct);
        await new MongoIntegrationCatalogStore(_database).MigrateAsync(ct);

        var indexes = await (await tools.Indexes.ListAsync(ct)).ToListAsync(ct);
        Assert.DoesNotContain(indexes, index => index["name"].AsString == "ExposedName_1");
        var scoped = Assert.Single(indexes, index => index["name"].AsString == "TenantId_1_ExposedName_1");
        Assert.True(scoped.GetValue("unique", false).ToBoolean());
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
