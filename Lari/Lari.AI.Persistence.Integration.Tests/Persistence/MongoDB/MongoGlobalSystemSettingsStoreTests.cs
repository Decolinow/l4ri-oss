using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

public sealed class MongoGlobalSystemSettingsStoreTests
{
    [Fact]
    public async Task Constructor_UsesOnlyDefaultIdIndex_AndSupportsUpsertFlow()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_global_settings"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoGlobalSystemSettingsStore(database);
            var defaults = await store.GetAsync(TestContext.Current.CancellationToken);

            var updated = defaults with
            {
                FirstTenantId = "default",
                Version = defaults.Version
            };

            await store.UpsertAsync(updated, defaults.Version, TestContext.Current.CancellationToken);

            var persisted = await store.GetAsync(TestContext.Current.CancellationToken);
            Assert.Equal(defaults.Version + 1, persisted.Version);
            Assert.Equal("default", persisted.FirstTenantId);

            var indexesCursor = await database.GetCollection<BsonDocument>("global_system_settings")
                .Indexes.ListAsync(TestContext.Current.CancellationToken);
            var indexes = await indexesCursor.ToListAsync(TestContext.Current.CancellationToken);

            Assert.Single(indexes);
            Assert.Contains(indexes, index =>
                index["key"].AsBsonDocument.Names.SequenceEqual(["_id"]));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(
                database,
                TestContext.Current.CancellationToken);
        }
    }
}
