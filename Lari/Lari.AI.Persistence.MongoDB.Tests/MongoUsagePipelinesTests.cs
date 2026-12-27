using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Offline checks of the aggregation pipelines of the usage stores (no database): the rendered stages are pinned, so a change of a
/// rule shows up here and in the oracle tests that run them against a database.
/// </summary>
public sealed class MongoUsagePipelinesTests
{
    static MongoUsagePipelinesTests()
    {
        Lari.AI.Persistence.MongoDB.Serialization.LariMongoSerialization.Configure();
        BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
    }

    private static string Json(BsonValue value) => value.ToJson(new JsonWriterSettings { Indent = false, OutputMode = JsonOutputMode.CanonicalExtendedJson });

    [Fact]
    public void ADimensionIsTrimmedAndAMissingOneIsTheEmptyString()
        => Assert.Equal(
            """{ "$trim" : { "input" : { "$ifNull" : ["$UserId", ""] } } }""",
            Json(MongoUsagePipelines.Normalize("UserId")));

    [Fact]
    public void TheLedgerGroupKeysTheDayAndTheDimensionTupleAndSumsTheMeasures()
    {
        var group = MongoUsagePipelines.LedgerGroup()["$group"].AsBsonDocument;
        var key = group["_id"].AsBsonDocument;

        Assert.Equal(["Day", "UserId", "AgentId", "Provider", "Model", "Purpose", "Executor", "Operation", "Currency"], key.Names);
        Assert.Equal(
            """{ "$dateToString" : { "format" : "%Y-%m-%d", "date" : "$Timestamp.DateTime", "timezone" : "UTC" } }""",
            Json(key["Day"]));
        Assert.Equal(
            $$"""{ "$cond" : [{ "$eq" : ["$Purpose", { "$numberInt" : "{{(int)EmbeddingUsagePurpose.GenerationUnpriced}}" }] }, { "$trim" : { "input" : { "$ifNull" : ["$Collection", ""] } } }, ""] }""",
            Json(key["Operation"]));
        Assert.Equal(
            """{ "$let" : { "vars" : { "c" : { "$trim" : { "input" : { "$ifNull" : ["$Currency", ""] } } } }, "in" : { "$cond" : [{ "$eq" : ["$$c", ""] }, "USD", "$$c"] } } }""",
            Json(key["Currency"]));
        Assert.Equal(
            ["_id", "Calls", "Tokens", "InputTokens", "OutputTokens", "CacheReadTokens", "CacheWriteTokens", "CacheWrite1hTokens", "ReasoningTokens", "Cost", "UnpricedCalls", "UnavailableCalls", "EstimatedCalls", "PartialCalls", "AgentName"],
            group.Names);
        // The name is not part of the key: the greatest non-blank trimmed name of the group.
        Assert.Equal(
            """{ "$max" : { "$trim" : { "input" : { "$ifNull" : ["$AgentName", ""] } } } }""",
            Json(group["AgentName"]));
        Assert.Equal("""{ "$sum" : "$Cost" }""", Json(group["Cost"]));
        Assert.Equal(
            """{ "$sum" : { "$cond" : [{ "$eq" : [{ "$ifNull" : ["$Cost", null] }, null] }, { "$numberInt" : "1" }, { "$numberInt" : "0" }] } }""",
            Json(group["UnpricedCalls"]));
        Assert.Equal(
            """{ "$sum" : { "$cond" : [{ "$eq" : ["$UsageUnavailable", true] }, { "$numberInt" : "1" }, { "$numberInt" : "0" }] } }""",
            Json(group["UnavailableCalls"]));
    }

    [Fact]
    public void TheBrandSumMatchesTheTenantTheWindowTheBrandAndLeavesOutUnpricedGenerations()
    {
        var since = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var filter = MongoEmbeddingUsageStore.BrandSumFilter("tenant-a", "brand-a", since, since.AddDays(1))
            .Render(new RenderArgs<EmbeddingUsageRecord>(BsonSerializer.LookupSerializer<EmbeddingUsageRecord>(), BsonSerializer.SerializerRegistry));

        Assert.Equal("tenant-a", filter["TenantId"].AsString);
        Assert.Equal("brand-a", filter["BrandId"].AsString);
        Assert.Equal(["$gte", "$lt"], filter["Timestamp"].AsBsonDocument.Names);
        Assert.Equal((int)EmbeddingUsagePurpose.GenerationUnpriced, filter["Purpose"]["$ne"].ToInt32());
    }

    /// <summary>The blank brand is refused before anything is sent, so no server is needed.</summary>
    [Fact]
    public async Task TheBrandSumRefusesABlankBrand()
    {
        var store = new MongoEmbeddingUsageStore(new MongoClient("mongodb://127.0.0.1:1/?serverSelectionTimeoutMS=200").GetDatabase("brand_sum"));

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SumByBrandAsync("t", " ", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheGenerationGroupReadsTheLineItem()
    {
        var group = MongoUsagePipelines.GenerationGroup()["$group"].AsBsonDocument;

        Assert.Equal(["Day", "UserId", "AgentId", "Provider", "Model", "Operation", "Currency"], group["_id"].AsBsonDocument.Names);
        Assert.Contains("$LineItem.ProviderName", Json(group["_id"]["Provider"]));
        Assert.Contains("$ModelId", Json(group["_id"]["Model"]));
        Assert.Contains("$LineItem.Currency", Json(group["_id"]["Currency"]));
        Assert.Equal("""{ "$sum" : "$LineItem.Units" }""", Json(group["Units"]));
        Assert.Equal("""{ "$sum" : "$LineItem.TotalCost" }""", Json(group["Cost"]));
        Assert.Equal(
            """{ "$sum" : { "$cond" : [{ "$eq" : ["$Unpriced", true] }, { "$numberInt" : "1" }, { "$numberInt" : "0" }] } }""",
            Json(group["UnpricedCalls"]));
    }

    [Fact]
    public void TheSessionsGroupUsesTheCreationDayAndTheDefaultAgent()
    {
        var group = MongoUsagePipelines.SessionsGroup()["$group"].AsBsonDocument;

        Assert.Contains("$CreatedAt.DateTime", Json(group["_id"]["Day"]));
        Assert.Equal("""{ "$ifNull" : ["$DefaultAgentId.Value", null] }""", Json(group["_id"]["AgentId"]));
        Assert.Equal("""{ "$sum" : { "$numberInt" : "1" } }""", Json(group["Sessions"]));
    }

    [Fact]
    public void TheBudgetSumGroupsByUserAgentAndCurrency()
    {
        var group = MongoUsagePipelines.SumGroup()["$group"].AsBsonDocument;

        Assert.Equal(["UserId", "AgentId", "Currency"], group["_id"].AsBsonDocument.Names);
        Assert.Equal(["_id", "Tokens", "Cost", "CacheReadTokens", "CacheWriteTokens"], group.Names);
    }

    [Fact]
    public void TheDayCountKeepsOnlyTheDaySourceBeforeGrouping()
    {
        var stages = MongoUsagePipelines.DayCounts("Timestamp");

        Assert.Equal("""{ "$project" : { "_id" : { "$numberInt" : "0" }, "Timestamp.DateTime" : { "$numberInt" : "1" } } }""", Json(stages[0]));
        Assert.Equal(["$group"], stages[1].Names);
    }

    [Fact]
    public void TheWindowIsAComparisonOfTheWholeTimestampWithAnExclusiveEnd()
    {
        var since = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
        var filter = MongoEmbeddingUsageStore.BuildWindowFilter("t", since, since.AddDays(1))
            .Render(new RenderArgs<EmbeddingUsageRecord>(BsonSerializer.LookupSerializer<EmbeddingUsageRecord>(), BsonSerializer.SerializerRegistry));

        Assert.Equal("t", filter["TenantId"].AsString);
        Assert.True(filter["Timestamp"].AsBsonDocument.Contains("$gte"));
        Assert.True(filter["Timestamp"].AsBsonDocument.Contains("$lt"));
        Assert.False(filter["Timestamp"].AsBsonDocument.Contains("$lte"));
        Assert.True(filter["Timestamp"]["$gte"].IsBsonDocument); // the sub-document { DateTime, Ticks, Offset }
    }

    [Fact]
    public void ThePipelineStartsWithTheRenderedMatch()
    {
        var pipeline = MongoUsagePipelines.Build(
            MongoEmbeddingUsageStore.BuildWindowFilter("t", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1)),
            [MongoUsagePipelines.LedgerGroup()]);

        var stages = pipeline.Render(new RenderArgs<EmbeddingUsageRecord>(BsonSerializer.LookupSerializer<EmbeddingUsageRecord>(), BsonSerializer.SerializerRegistry)).Documents;

        Assert.Equal(["$match"], stages[0].Names);
        Assert.Equal(["$group"], stages[1].Names);
    }

    [Fact]
    public void AResultRowReadsBackIntoARollupRow()
    {
        var row = new BsonDocument
        {
            {
                "_id", new BsonDocument
                {
                    { "Day", "2026-03-10" }, { "UserId", "u" }, { "AgentId", "" }, { "Provider", "anthropic" }, { "Model", "m" },
                    { "Purpose", 5 }, { "Executor", "lari" }, { "Operation", "" }, { "Currency", "EUR" }
                }
            },
            { "Calls", 3 }, { "Tokens", 70L }, { "InputTokens", 0 }, { "OutputTokens", 0 }, { "CacheReadTokens", 0 }, { "CacheWriteTokens", 0 },
            { "CacheWrite1hTokens", 0 }, { "ReasoningTokens", 4 }, { "Cost", new Decimal128(1.5m) }, { "UnpricedCalls", 1 },
            { "UnavailableCalls", 0 }, { "EstimatedCalls", 0 }, { "PartialCalls", 2 }
        };

        var read = MongoUsagePipelines.ReadLedgerRow("t", row);

        Assert.Equal(
            new UsageRollupRow("t", new DateOnly(2026, 3, 10), UsageRollupKind.Ledger, "u", "", "anthropic", "m", 5, "lari", "", "EUR",
                new UsageMeasures(Calls: 3, Tokens: 70, ReasoningTokens: 4, Cost: 1.5m, UnpricedCalls: 1, PartialCalls: 2)),
            read);
    }

    [Fact]
    public void ASumOfOnlyIntegersReadsAsADecimalToo()
    {
        // $sum over rows that all lack a cost returns the integer 0, not a Decimal128.
        Assert.Equal(0m, MongoUsagePipelines.ReadDecimal(new BsonDocument("Cost", 0), "Cost"));
        Assert.Equal(0m, MongoUsagePipelines.ReadDecimal(new BsonDocument(), "Cost"));
    }

    [Fact]
    public void ADefaultAgentReadsBackFromAUuidOrNothing()
    {
        var id = Guid.NewGuid();
        var uuid = new BsonBinaryData(id, GuidRepresentation.Standard);

        Assert.Equal(id.ToString(), MongoUsagePipelines.ReadAgent(new BsonDocument("AgentId", uuid)));
        Assert.Equal(string.Empty, MongoUsagePipelines.ReadAgent(new BsonDocument("AgentId", BsonNull.Value)));
        Assert.Equal(string.Empty, MongoUsagePipelines.ReadAgent(new BsonDocument()));
    }
}
