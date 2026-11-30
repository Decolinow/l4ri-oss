using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

public sealed class MongoRunStoreTests
{
    [Fact]
    public async Task Constructor_CreatesOnlyExpectedIndexesForRunsAndSteps()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_store"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoRunStore(database);
            if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => store.MigrateAsync(TestContext.Current.CancellationToken)))
            {
                Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
            }

            var runIndexesCursor = await database.GetCollection<BsonDocument>("agent_runs")
                .Indexes.ListAsync(TestContext.Current.CancellationToken);
            var runIndexes = await runIndexesCursor.ToListAsync(TestContext.Current.CancellationToken);

            // `_id_` is always present, `State` serves state-only lookups, the
            // compound State + LastHeartbeatAt index serves ListStaleByStateAsync,
            // and the run history (SearchAsync) indexes, all led by the tenant, serve the filters and the keyset order.
            Assert.Equal(10, runIndexes.Count);
            Assert.Contains(runIndexes, index =>
                index["key"].AsBsonDocument.Names.SequenceEqual(["_id"]));
            Assert.Contains(runIndexes, index =>
                index["key"].AsBsonDocument.Names.SequenceEqual(["State"]));
            Assert.Contains(runIndexes, index =>
                index["key"].AsBsonDocument.Names.SequenceEqual(["State", "LastHeartbeatAt"]));
            Assert.Contains(runIndexes, index =>
                index["name"].AsString == "ix_agent_runs_tenant_owner_created" &&
                index["key"].AsBsonDocument.Names.SequenceEqual(["TenantId", "UserId", "CreatedAt", "_id"]));

            await store.AppendStepAsync(
                new RunStep(
                    Guid.NewGuid(),
                    Sequence: 1,
                    StepType: "tool",
                    Payload: "{}",
                    Timestamp: DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);

            var stepIndexesCursor = await database.GetCollection<BsonDocument>("run_steps")
                .Indexes.ListAsync(TestContext.Current.CancellationToken);
            var stepIndexes = await stepIndexesCursor.ToListAsync(TestContext.Current.CancellationToken);

            // Only default `_id_` index is needed for append-only run steps.
            Assert.Single(stepIndexes);
            Assert.Contains(stepIndexes, index =>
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
