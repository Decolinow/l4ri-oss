using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.Persistence.MongoDB.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// The mapping, the claim filter and update, the TTL index and the registration of the MongoDB scheduled trigger run store, without a
/// server. The atomic claim itself (two replicas, one winner) needs a real MongoDB and is not covered here.
/// </summary>
public sealed class MongoScheduledTriggerRunStoreTests
{
    private static BsonDocument Render<T>(FilterDefinition<T> filter)
        => filter.Render(new RenderArgs<T>(BsonSerializer.SerializerRegistry.GetSerializer<T>(), BsonSerializer.SerializerRegistry));

    private static BsonDocument Render<T>(UpdateDefinition<T> update)
        => update.Render(new RenderArgs<T>(BsonSerializer.SerializerRegistry.GetSerializer<T>(), BsonSerializer.SerializerRegistry)).AsBsonDocument;

    [Fact]
    public void Document_RoundTripsARecordInUtc()
    {
        var started = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(-3));
        var record = new ScheduledTriggerRunRecord("t", "tenant", started, started.AddSeconds(5), ScheduledTriggerOutcome.Failed, "boom");

        var back = ScheduledTriggerRunDocument.FromRecord(record, TimeSpan.FromDays(1)).ToRecord();

        Assert.Equal(record, back with { LastStartedAt = back.LastStartedAt, LastFinishedAt = back.LastFinishedAt });
        Assert.Equal(started.UtcDateTime, back.LastStartedAt.UtcDateTime);
        Assert.Equal(started.AddSeconds(5).UtcDateTime, back.LastFinishedAt!.Value.UtcDateTime);
        Assert.Equal(TimeSpan.Zero, back.LastStartedAt.Offset);
    }

    [Fact]
    public void Document_MapsARunningRecordAndAnUnknownOutcome()
    {
        var started = DateTimeOffset.UtcNow;
        var document = ScheduledTriggerRunDocument.FromRecord(
            new ScheduledTriggerRunRecord("t", "x", started, null, ScheduledTriggerOutcome.Running), TimeSpan.FromDays(1));

        Assert.Null(document.ToRecord().LastFinishedAt);
        Assert.Equal(ScheduledTriggerOutcome.Running, document.ToRecord().LastOutcome);
        Assert.Equal("t\nx", document.Id);
    }

    [Fact]
    public void ClaimFilter_MatchesTheKeyAndAnIntervalThatHasEnded()
    {
        var started = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

        var filter = Render(MongoScheduledTriggerRunStore.ClaimFilter("t", "x", started, TimeSpan.FromMinutes(10)));

        Assert.Equal("t\nx", filter["_id"].AsString);
        Assert.Equal(new DateTime(2026, 12, 16, 9, 50, 0, DateTimeKind.Utc), filter["StartedAtUtc"]["$lte"].ToUniversalTime());
    }

    [Fact]
    public void ClaimSinceFilter_MatchesARunThatStartedBeforeTheBoundary()
    {
        var midnight = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.FromHours(-3));

        var filter = Render(MongoScheduledTriggerRunStore.ClaimSinceFilter("t", "x", midnight));

        Assert.Equal("t\nx", filter["_id"].AsString);
        Assert.Equal(new DateTime(2026, 12, 16, 3, 0, 0, DateTimeKind.Utc), filter["StartedAtUtc"]["$lt"].ToUniversalTime());
    }

    [Fact]
    public void ClaimUpdate_WritesARunningRecordAndTheExpiryBeyondTheInterval()
    {
        var started = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

        var set = Render(MongoScheduledTriggerRunStore.ClaimUpdate("t", "x", started, TimeSpan.FromMinutes(10)))["$set"].AsBsonDocument;

        Assert.Equal("Running", set["Outcome"].AsString);
        Assert.True(set["FinishedAtUtc"].IsBsonNull);
        Assert.Equal(
            new DateTime(2026, 12, 16, 10, 10, 0, DateTimeKind.Utc) + MongoScheduledTriggerRunStore.RetentionAfterInterval,
            set["ExpiresAtUtc"].ToUniversalTime());
    }

    [Fact]
    public void ExpiryIndex_IsATtlIndexThatExpiresAtTheStoredDate()
    {
        var model = MongoScheduledTriggerRunStore.ExpiryIndexModel;

        Assert.Equal(TimeSpan.Zero, model.Options.ExpireAfter);
        Assert.Equal(
            ["ExpiresAtUtc"],
            model.Keys.Render(new RenderArgs<ScheduledTriggerRunDocument>(
                BsonSerializer.SerializerRegistry.GetSerializer<ScheduledTriggerRunDocument>(), BsonSerializer.SerializerRegistry)).Names.ToArray());
    }

    [Fact]
    public void Store_IsDurable_AndRegistersWithItsMigration()
    {
        var services = new ServiceCollection();

        services.AddLariMongoScheduledTriggerRunStore();

        Assert.Single(services, d => d.ServiceType == typeof(IScheduledTriggerRunStore) && d.ImplementationFactory is not null);
        Assert.Single(services, d => d.ServiceType == typeof(IMongoCollectionMigration) && d.ImplementationFactory is not null);
        Assert.Single(services, d => d.ServiceType == typeof(MongoScheduledTriggerRunStore));
    }
}
