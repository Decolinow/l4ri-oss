using Lari.AI.Core.Identity.Domain;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Behavior of <see cref="MongoLoginAttemptStore"/> against a real MongoDB; skipped when none is reachable.</summary>
public sealed class MongoLoginAttemptStoreTests
{
    private static async Task<IMongoDatabase> RequireDatabaseAsync()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_login_attempts"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        return database;
    }

    [Fact]
    public async Task State_RoundTripsAndSurvivesANewStoreInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = await RequireDatabaseAsync();
        try
        {
            var first = new MongoLoginAttemptStore(database);
            await first.MigrateAsync(ct);
            var lockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
            Assert.Null(await first.GetAsync("default:alice", ct));

            await first.SetAsync("default:alice", new LoginAttemptState(3, lockedUntil), ct);
            var second = new MongoLoginAttemptStore(database);
            await second.MigrateAsync(ct);
            var loaded = await second.GetAsync("default:alice", ct);

            Assert.NotNull(loaded);
            Assert.Equal(3, loaded!.FailureCount);
            Assert.Equal(lockedUntil.ToUnixTimeMilliseconds(), loaded.LockedUntil!.Value.ToUnixTimeMilliseconds());
            Assert.Null(await second.GetAsync("default:bob", ct));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Migration_CreatesAnExpiryIndexAndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = await RequireDatabaseAsync();
        try
        {
            var store = new MongoLoginAttemptStore(database);
            await store.MigrateAsync(ct);
            await store.MigrateAsync(ct);

            var cursor = await database.GetCollection<global::MongoDB.Bson.BsonDocument>("login_attempts")
                .Indexes.ListAsync(ct);
            var indexes = await cursor.ToListAsync(ct);
            Assert.Contains(indexes, index => index.Contains("expireAfterSeconds"));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }
}
