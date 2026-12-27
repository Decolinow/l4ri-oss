using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Serialization;

public sealed class MongoModelUsageKeySerializationTests
{
    public MongoModelUsageKeySerializationTests() => LariMongoSerialization.Configure();

    private static BsonDocument Entry(string modelId, int input, int output, decimal cost) => new()
    {
        { "Tokens", new BsonDocument { { "InputTokens", input }, { "OutputTokens", output } } },
        { "Cost", new BsonDecimal128(cost) },
        { "Provider", "google-gemini" },
        { "ModelId", modelId }
    };

    private static ChatSession Read(BsonDocument modelUsage)
    {
        var document = new ChatSession(Guid.NewGuid(), "tenant-a", DateTimeOffset.UnixEpoch).ToBsonDocument();
        document["ModelUsage"] = modelUsage;
        return BsonSerializer.Deserialize<ChatSession>(document);
    }

    [Fact]
    public void AKeyWithDotsOrDollars_IsStoredWithoutThem_AndReadBackUnchanged()
    {
        const string key = "google-gemini|gemini-3.8-flash$%2E";
        var session = new ChatSession(Guid.NewGuid(), "tenant-a", DateTimeOffset.UnixEpoch)
        {
            ModelUsage = { [key] = new("google-gemini", "gemini-3.8-flash$%2E", new(1, 2), 0.5m) }
        };

        var document = session.ToBsonDocument();

        var stored = Assert.Single(document["ModelUsage"].AsBsonDocument.Names);
        Assert.DoesNotContain('.', stored);
        Assert.DoesNotContain('$', stored);
        Assert.Equal(key, Assert.Single(BsonSerializer.Deserialize<ChatSession>(document).ModelUsage).Key);
    }

    [Fact]
    public void EntriesNestedByAnEarlierVersion_AreReadAsOneEntryPerModel()
    {
        // What a dotted key in a field path left behind: one level of nesting per dot, the entry itself at the bottom.
        var shorter = Entry("gemini-3", 1, 1, 0.1m);
        shorter.Add("8-flash", Entry("gemini-3.8-flash", 10, 20, 1m));
        shorter.Add("1-pro", Entry("gemini-3.1-pro", 100, 200, 2m));

        var session = Read(new BsonDocument
        {
            { "google-gemini|gemini-3", shorter },
            { "google-gemini|claude-4", new BsonDocument("5", Entry("claude-4.5", 7, 8, 3m)) },
            // The same model, counted again after the upgrade.
            { "google-gemini|gemini-3%2E8-flash", Entry("gemini-3.8-flash", 5, 5, 0.5m) }
        });

        Assert.Equal(
            ["google-gemini|claude-4.5", "google-gemini|gemini-3", "google-gemini|gemini-3.1-pro", "google-gemini|gemini-3.8-flash"],
            session.ModelUsage.Keys.Order(StringComparer.Ordinal));
        var merged = session.ModelUsage["google-gemini|gemini-3.8-flash"];
        Assert.Equal((15, 25, 1.5m), (merged.Tokens.InputTokens, merged.Tokens.OutputTokens, merged.Cost));
        Assert.Equal((1, 1, 0.1m), (session.ModelUsage["google-gemini|gemini-3"].Tokens.InputTokens,
            session.ModelUsage["google-gemini|gemini-3"].Tokens.OutputTokens, session.ModelUsage["google-gemini|gemini-3"].Cost));
        Assert.All(session.ModelUsage, pair => Assert.Equal(pair.Key, pair.Value.Key));
    }
}
