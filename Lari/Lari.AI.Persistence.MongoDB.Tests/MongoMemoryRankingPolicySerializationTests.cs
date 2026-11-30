using Lari.AI.Core.Memory.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// A ranking policy stored before <c>AutoInjectUsePreviousMessage</c> existed has no such element. The record's constructor default
/// (<c>true</c>) must be what the policy reads as after the upgrade: the previous behaviour (the previous user message joins the recall
/// query) is kept, not switched off.
/// </summary>
public sealed class MongoMemoryRankingPolicySerializationTests
{
    public MongoMemoryRankingPolicySerializationTests() => LariMongoSerialization.Configure();

    [Fact]
    public void ADocumentStoredWithoutAutoInjectUsePreviousMessage_ReadsAsTrue()
    {
        var document = MemoryRankingPolicy.CreateDefault("tenant-a").ToBsonDocument();
        Assert.True(document.Contains("AutoInjectUsePreviousMessage"));
        document.Remove("AutoInjectUsePreviousMessage");

        var policy = BsonSerializer.Deserialize<MemoryRankingPolicy>(document);

        Assert.True(policy.AutoInjectUsePreviousMessage);
    }

    [Fact]
    public void AnExplicitFalse_IsKept()
    {
        var document = (MemoryRankingPolicy.CreateDefault("tenant-a") with { AutoInjectUsePreviousMessage = false }).ToBsonDocument();

        Assert.False(BsonSerializer.Deserialize<MemoryRankingPolicy>(document).AutoInjectUsePreviousMessage);
    }
}
