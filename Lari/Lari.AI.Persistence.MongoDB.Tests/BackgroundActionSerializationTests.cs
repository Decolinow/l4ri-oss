using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>Offline checks (no database needed) that a background action survives the BSON round trip the MongoDB store relies on.</summary>
public sealed class BackgroundActionSerializationTests
{
    public BackgroundActionSerializationTests() => LariMongoSerialization.Configure();

    private static BackgroundAction Full()
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        return new BackgroundAction(
            BackgroundActionId.New(), "tenant-a", "user-1", Guid.NewGuid(), Guid.NewGuid(), "call-1", "send_email", ToolRisk.Write,
            BackgroundActionStatus.Running, at, at.AddDays(7), "tenant-a|run|call-1")
        {
            AgentName = "Mailer",
            RootRunId = Guid.NewGuid(),
            SessionId = "s",
            Annotation = "Sending ${to}",
            RequiresApproval = true,
            ArgumentsSummary = "to=a@b.c",
            ProtectedArguments = "cipher",
            ArgumentsIv = "iv",
            DecidedBy = "approver",
            DecidedAt = at.AddMinutes(1),
            DecisionReason = "ok",
            StartedAt = at.AddMinutes(2),
            Attempts = 2,
            Result = "r",
            ResultTruncated = true,
            ResultReference = "tool-output/x",
            Error = "e",
            ErrorCode = "c",
            NextAttemptAt = at.AddMinutes(3),
            LeaseOwner = "node",
            LeaseExpiresAt = at.AddMinutes(4),
            FencingToken = 3,
            RetainUntil = at.AddDays(30),
            Version = 5
        };
    }

    [Fact]
    public void ARunningAction_RoundTripsThroughBsonWithEveryField()
    {
        var action = Full();

        var document = action.ToBsonDocument();
        var loaded = BsonSerializer.Deserialize<BackgroundAction>(document);

        Assert.Equal(action, loaded);
        Assert.Equal(action.Id, document["_id"].AsString);
    }

    [Fact]
    public void AnOlderDocumentWithoutTheNewerFields_StillLoads()
    {
        var document = Full().ToBsonDocument();
        foreach (var name in new[] { nameof(BackgroundAction.ResultReference), nameof(BackgroundAction.NextAttemptAt), nameof(BackgroundAction.RetainUntil), nameof(BackgroundAction.FencingToken) })
        {
            document.Remove(name);
        }

        var loaded = BsonSerializer.Deserialize<BackgroundAction>(document);

        Assert.Null(loaded.ResultReference);
        Assert.Null(loaded.NextAttemptAt);
        Assert.Equal(0, loaded.FencingToken);
    }

    [Fact]
    public void ADateTimeOffset_IsStoredWithItsUtcDateFirst_SoMongoSortsAndRangesByTheInstant()
    {
        var east = new DateTimeOffset(2026, 3, 1, 21, 0, 0, TimeSpan.FromHours(9));

        var stored = (BsonDocument)new BackgroundAction(
            BackgroundActionId.New(), "t", "u", Guid.NewGuid(), Guid.NewGuid(), "c", "tool", ToolRisk.Write,
            BackgroundActionStatus.Approved, east, east.AddDays(1), "k").ToBsonDocument()[nameof(BackgroundAction.RequestedAt)];

        Assert.Equal("DateTime", stored.Names.First());
        Assert.Equal(east.UtcDateTime, stored["DateTime"].ToUniversalTime());
    }

    [Fact]
    public void TheStoredForm_HasEveryTimestampInUtc_SoABoundIsExactWhateverTheCallerOffset()
    {
        var offset = TimeSpan.FromHours(-8);
        var at = new DateTimeOffset(2026, 3, 1, 4, 0, 0, offset);
        var action = Full() with
        {
            RequestedAt = at,
            ExpiresAt = at.AddDays(1),
            DecidedAt = at,
            StartedAt = at,
            FinishedAt = at,
            NextAttemptAt = at,
            LeaseExpiresAt = at,
            RetainUntil = at
        };

        var canonical = Lari.AI.Persistence.MongoDB.BackgroundActions.MongoBackgroundActionStore.Canonical(action);

        Assert.Equal(action, canonical);
        foreach (var value in new[]
                 {
                     canonical.RequestedAt, canonical.ExpiresAt, canonical.DecidedAt!.Value, canonical.StartedAt!.Value,
                     canonical.FinishedAt!.Value, canonical.NextAttemptAt!.Value, canonical.LeaseExpiresAt!.Value, canonical.RetainUntil!.Value
                 })
        {
            Assert.Equal(TimeSpan.Zero, value.Offset);
        }
    }

    [Fact]
    public void TheStatusIsStoredAsItsNumber_SoOnlyAppendingMembersIsSafe()
        => Assert.Equal((int)BackgroundActionStatus.Running, Full().ToBsonDocument()[nameof(BackgroundAction.Status)].AsInt32);
}
