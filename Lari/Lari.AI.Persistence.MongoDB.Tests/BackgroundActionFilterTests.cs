using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Persistence.MongoDB.BackgroundActions;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Renders the filters of <see cref="MongoBackgroundActionStore"/> offline, so a filter the driver cannot translate (or translates in a way
/// that drops a condition) is caught without a database. The live behaviour is covered by the contract suite in the persistence integration tests.
/// </summary>
public sealed class BackgroundActionFilterTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    public BackgroundActionFilterTests() => LariMongoSerialization.Configure();

    private static BsonDocument Render(FilterDefinition<BackgroundAction> filter)
        => filter.Render(new RenderArgs<BackgroundAction>(BsonSerializer.LookupSerializer<BackgroundAction>(), BsonSerializer.SerializerRegistry));

    [Fact]
    public void TheListFilter_AlwaysCarriesTheTenant_AndEachSetFilter()
    {
        var all = Render(MongoBackgroundActionStore.ListFilter(new BackgroundActionQuery("tenant-a")
        {
            UserId = "u",
            AgentId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            SessionId = "s",
            ToolName = "send.email",
            Statuses = [BackgroundActionStatus.Approved, BackgroundActionStatus.Running],
            Since = Now,
            Cursor = BackgroundActionCursor.Encode(
                new BackgroundAction("bga_AAAAAAAAAAAAAAAAAAAAAA", "t", "u", Guid.Empty, Guid.Empty, "c", "tool", Lari.AI.Core.Tools.Domain.ToolRisk.Write, BackgroundActionStatus.Approved, Now, Now, "k"))
        })).ToJson();

        foreach (var expected in new[] { "TenantId", "UserId", "AgentId", "RunId", "SessionId", "ToolName", "Status", "RequestedAt", "_id", "$or" })
        {
            Assert.Contains(expected, all);
        }

        Assert.Contains("tenant-a", all);
        // The tool name is matched literally (a dot is not "any character") and without regard to case.
        Assert.Contains("send\\\\.email", all);
    }

    [Fact]
    public void TheListFilterOfAnEmptyQuery_IsJustTheTenant()
    {
        var json = Render(MongoBackgroundActionStore.ListFilter(new BackgroundActionQuery("tenant-a"))).ToJson();

        Assert.Contains("tenant-a", json);
        Assert.DoesNotContain("UserId", json);
        Assert.DoesNotContain("$or", json);
    }

    [Fact]
    public void AMalformedCursor_AddsNoCondition()
    {
        var json = Render(MongoBackgroundActionStore.ListFilter(new BackgroundActionQuery("t") { Cursor = "not-a-cursor" })).ToJson();

        Assert.DoesNotContain("$or", json);
    }

    [Fact]
    public void TheQueueFilters_RenderTheirStatusAndTimeConditions()
    {
        var claimable = Render(MongoBackgroundActionStore.ClaimableFilter(Now)).ToJson();
        var stale = Render(MongoBackgroundActionStore.StaleRunningFilter(Now)).ToJson();
        var pending = Render(MongoBackgroundActionStore.ExpiredPendingFilter(Now)).ToJson();
        var retention = Render(MongoBackgroundActionStore.RetentionExpiredFilter(Now)).ToJson();

        Assert.Contains("NextAttemptAt", claimable);
        Assert.Contains("$lte", claimable);
        Assert.Contains($"{(int)BackgroundActionStatus.Approved}", claimable);
        Assert.Contains("LeaseExpiresAt", stale);
        Assert.Contains($"{(int)BackgroundActionStatus.Running}", stale);
        Assert.Contains("ExpiresAt", pending);
        Assert.Contains($"{(int)BackgroundActionStatus.PendingApproval}", pending);
        Assert.Contains("RetainUntil", retention);
    }

    [Fact]
    public void ADateInANonUtcOffset_IsComparedAsItsUtcInstant()
    {
        var offset = new DateTimeOffset(2026, 3, 1, 15, 0, 0, TimeSpan.FromHours(3));

        Assert.Equal(
            Render(MongoBackgroundActionStore.ExpiredPendingFilter(Now)).ToJson(),
            Render(MongoBackgroundActionStore.ExpiredPendingFilter(offset)).ToJson());
    }
}
