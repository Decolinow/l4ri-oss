using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Renders the filters, sort and pipelines of <see cref="MongoRunStore.SearchAsync"/> offline, so a condition the driver drops or translates
/// differently is caught without a database. The live behaviour is covered by the shared contract suite in the persistence integration tests.
/// </summary>
public sealed class MongoRunSearchTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    static MongoRunSearchTests()
    {
        LariMongoSerialization.Configure();
        BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
    }

    private static BsonDocument Render(FilterDefinition<MongoAgentRun> filter)
        => filter.Render(new RenderArgs<MongoAgentRun>(BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry));

    private static string Json(BsonValue value) => value.ToJson(new JsonWriterSettings { Indent = false, OutputMode = JsonOutputMode.CanonicalExtendedJson });

    [Fact]
    public void ADefaultQueryFiltersOnTheTenantOnly()
    {
        var rendered = Render(MongoRunSearch.Filter(new RunSearchQuery("tenant-a")));

        Assert.Equal(["TenantId"], rendered.Names);
        Assert.Equal("tenant-a", rendered["TenantId"].AsString);
    }

    [Fact]
    public void EverySetFilterIsPartOfTheRenderedFilter()
    {
        var json = Render(MongoRunSearch.Filter(new RunSearchQuery("tenant-a")
        {
            OwnerUserId = "u",
            AgentId = Guid.NewGuid(),
            AgentName = "Billing",
            States = [AgentRunState.Failed, AgentRunState.TimedOut],
            CreatedFrom = At,
            CreatedTo = At.AddDays(1),
            Text = "order 4711",
            SessionId = "s",
            Provider = "openrouter",
            Model = "m",
            BrandId = "b",
            IncludeChildren = false
        })).ToJson();

        foreach (var expected in new[]
                 {
                     "TenantId", "UserId", "AgentId", "AgentName", "State", "$in", "CreatedAt", "$gte", "$lt", "InputPreview",
                     "SessionId", "ResolvedChatClientName", "ResolvedModelId", "BrandId", "ParentRunId"
                 })
        {
            Assert.Contains(expected, json);
        }
    }

    [Fact]
    public void TheTextIsEscapedAndCaseInsensitive_SoAPhraseNeverActsAsAPattern()
    {
        var regex = Render(MongoRunSearch.Filter(new RunSearchQuery("t") { Text = "1.2 (beta) [x] a*b" }))["InputPreview"].AsBsonRegularExpression;

        Assert.Equal("1\\.2 \\(beta\\) \\[x\\] a\\*b", regex.Pattern);
        Assert.Equal("i", regex.Options);
        Assert.Equal("a\\.\\*\\$", MongoRunSearch.EscapePattern("a.*$"));
        Assert.Equal("Äpfel_and 2", MongoRunSearch.EscapePattern("Äpfel_and 2"));
    }

    [Fact]
    public void TheCursorFilterIsStrictlyAfterThePositionInBothCreatedOrders()
    {
        var id = Guid.NewGuid();
        var desc = Render(MongoRunSearch.CursorFilter(new RunSearchCursor(RunSearchSort.CreatedDesc, At.UtcTicks, id))).ToJson();
        var asc = Render(MongoRunSearch.CursorFilter(new RunSearchCursor(RunSearchSort.CreatedAsc, At.UtcTicks, id))).ToJson();

        Assert.Contains("$lte", desc);
        Assert.Contains("$lt", desc);
        Assert.DoesNotContain("$gt", desc);
        Assert.Contains("$gte", asc);
        Assert.Contains("$gt", asc);
        Assert.DoesNotContain("$lt", asc);
        Assert.Contains("_id", desc);
    }

    [Fact]
    public void TheCreatedSortEndsWithTheRunId()
    {
        var sort = MongoRunSearch.Sort(RunSearchSort.CreatedDesc).Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry));
        var asc = MongoRunSearch.Sort(RunSearchSort.CreatedAsc).Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry));

        Assert.Equal(["CreatedAt", "_id"], sort.Names);
        Assert.Equal(-1, sort["_id"].AsInt32);
        Assert.Equal(1, asc["_id"].AsInt32);
    }

    [Fact]
    public void TheDurationStagesComputeTheDurationFromTheTicksAndKeysetTheOrder()
    {
        var first = MongoRunSearch.DurationStages(null, 51);
        Assert.Equal(["$addFields", "$sort", "$limit"], first.Select(stage => stage.GetElement(0).Name));
        Assert.Equal(
            """{ "$cond" : [{ "$eq" : [{ "$ifNull" : ["$CompletedAt.Ticks", null] }, null] }, { "$numberLong" : "-1" }, { "$max" : [{ "$numberLong" : "0" }, { "$subtract" : ["$CompletedAt.Ticks", { "$ifNull" : ["$StartedAt.Ticks", "$CreatedAt.Ticks"] }] }] }] }""",
            Json(first[0]["$addFields"][MongoRunSearch.DurationField]));
        Assert.Equal(["_durationTicks", "CreatedAt.Ticks", "_id.Value"], first[1]["$sort"].AsBsonDocument.Names);
        Assert.Equal(51, first[2]["$limit"].AsInt32);

        var id = Guid.NewGuid();
        var next = MongoRunSearch.DurationStages(new RunSearchCursor(RunSearchSort.DurationDesc, At.UtcTicks, id, 600_000_000), 51);
        Assert.Equal(["$addFields", "$match", "$sort", "$limit"], next.Select(stage => stage.GetElement(0).Name));
        var branches = next[1]["$match"]["$or"].AsBsonArray;
        Assert.Equal(3, branches.Count);
        Assert.Equal(600_000_000L, branches[0][MongoRunSearch.DurationField]["$lt"].AsInt64);
        Assert.Equal(At.UtcTicks, branches[1]["CreatedAt.Ticks"]["$lt"].AsInt64);
        Assert.Equal(id, branches[2]["_id.Value"]["$lt"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
    }

    [Fact]
    public void TheDurationPipelineLeadsWithTheRenderedFilter()
    {
        var pipeline = MongoRunSearch.DurationPipeline(new RunSearchQuery("tenant-a") { OwnerUserId = "u", Sort = RunSearchSort.DurationDesc }, 11);
        var stages = pipeline.Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry)).Documents.ToArray();

        Assert.Equal("$match", stages[0].GetElement(0).Name);
        Assert.Equal("u", stages[0]["$match"]["UserId"].AsString);
        Assert.Equal("$limit", stages[^1].GetElement(0).Name);
    }

    [Fact]
    public void TheStoredDocumentHasThePathsAndTypesTheRawStagesRelyOn_AndReadsBackWithTheComputedField()
    {
        var parent = AgentRunId.Create();
        var run = new AgentRun(
            AgentRunId.Create(), new Lari.AI.Core.Agents.Domain.AgentId(Guid.NewGuid()), new Lari.AI.Core.Agents.Domain.AgentVersionId(Guid.NewGuid()),
            AgentRunState.Completed, "input", "tenant-a", At)
        {
            UserId = "u", AgentName = "Billing", InputPreview = "preview", ParentRunId = parent, StartedAt = At.AddSeconds(1), CompletedAt = At.AddSeconds(31)
        };

        var document = MongoAgentRun.FromAgentRun(run).ToBsonDocument();

        // The id is a document with the guid inside (the sort and the keyset use "_id.Value"); so are the agent and the parent.
        Assert.Equal(BsonType.Document, document["_id"].BsonType);
        Assert.Equal(BsonType.Binary, document["_id"]["Value"].BsonType);
        Assert.Equal(run.Id.Value, document["_id"]["Value"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        Assert.Equal(BsonBinarySubType.UuidStandard, document["AgentId"]["Value"].AsBsonBinaryData.SubType);
        Assert.Equal(parent.Value, document["ParentRunId"]["Value"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        // The dates are documents with the ticks (the duration stage subtracts "CompletedAt.Ticks" and "StartedAt.Ticks").
        Assert.Equal(BsonType.Int64, document["CreatedAt"]["Ticks"].BsonType);
        Assert.Equal(run.CreatedAt.UtcTicks, document["CreatedAt"]["Ticks"].AsInt64);
        Assert.Equal(run.CompletedAt!.Value.UtcTicks - run.StartedAt!.Value.UtcTicks, document["CompletedAt"]["Ticks"].AsInt64 - document["StartedAt"]["Ticks"].AsInt64);
        Assert.Equal("Billing", document["AgentName"].AsString);
        Assert.Equal("preview", document["InputPreview"].AsString);
        Assert.Equal("u", document["UserId"].AsString);

        // A top-level run that has not ended stores nulls where a child run stores documents.
        var open = MongoAgentRun.FromAgentRun(run with { ParentRunId = null, CompletedAt = null, StartedAt = null }).ToBsonDocument();
        Assert.True(open["ParentRunId"].IsBsonNull);
        Assert.True(open["CompletedAt"].IsBsonNull);

        // The duration pipeline adds a field to the documents it returns: reading one back must ignore it.
        document["_durationTicks"] = 300_000_000L;
        Assert.Equal(run.Id, BsonSerializer.Deserialize<MongoAgentRun>(document).Id);
    }

    [Fact]
    public void TheFilterChoicesApplyThePrefixToTheAgentsAndTheOwnerIdsToTheOwners()
    {
        var query = new RunFilterChoicesQuery("tenant-a") { CreatedFrom = At, AgentNamePrefix = "bill.", OwnerUserIds = ["u1", "u2"] };

        var agents = Render(MongoRunSearch.ChoicesFilter(query, agents: true));
        var owners = Render(MongoRunSearch.ChoicesFilter(query, agents: false));
        Assert.Equal("^bill\\.", agents["AgentName"].AsBsonRegularExpression.Pattern);
        Assert.False(agents.Contains("UserId"));
        Assert.Equal(["u1", "u2"], owners["UserId"]["$in"].AsBsonArray.Select(value => value.AsString));
        Assert.False(owners.Contains("AgentName"));

        var stages = MongoRunSearch.ChoicesPipeline(query, agents: true, 100).Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry)).Documents.ToArray();
        Assert.Equal("$AgentId.Value", stages[1]["$group"]["_id"].AsString);
        Assert.Equal("$AgentName", stages[1]["$group"]["Name"]["$max"].AsString);
        Assert.Equal(101, stages[3]["$limit"].AsInt32);
        var ownerStages = MongoRunSearch.ChoicesPipeline(query, agents: false, 100).Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry)).Documents.ToArray();
        Assert.Equal("$UserId", ownerStages[1]["$group"]["_id"].AsString);
    }

    [Fact]
    public void TheLedgerCostFilterIsTheTenantTheWindowAndTheRunsOfPricedRows_AndTheGroupSumsPerRunAndCurrency()
    {
        LariMongoSerialization.Configure();
        var filter = Lari.AI.Persistence.MongoDB.Billing.MongoEmbeddingUsageStore.RunCostFilter("tenant-a", ["r1", "r2"], At, At.AddHours(1))
            .Render(new RenderArgs<Lari.AI.Core.Billing.Domain.EmbeddingUsageRecord>(
                BsonSerializer.LookupSerializer<Lari.AI.Core.Billing.Domain.EmbeddingUsageRecord>(), BsonSerializer.SerializerRegistry));
        var json = filter.ToJson();
        foreach (var expected in new[] { "TenantId", "Timestamp", "$gte", "$lte", "RunId", "$in", "r1", "Cost", "$ne" })
        {
            Assert.Contains(expected, json);
        }

        var group = Lari.AI.Persistence.MongoDB.Billing.MongoEmbeddingUsageStore.RunCostGroup()["$group"].AsBsonDocument;
        Assert.Equal(["Run", "Currency"], group["_id"].AsBsonDocument.Names);
        Assert.Equal("$RunId", group["_id"]["Run"].AsString);
        Assert.Equal("""{ "$sum" : "$Cost" }""", Json(group["Cost"]));
        Assert.Equal(
            """{ "$max" : { "$cond" : [{ "$eq" : ["$IsEstimated", true] }, 1, 0] } }""".Replace("1, 0", "{ \"$numberInt\" : \"1\" }, { \"$numberInt\" : \"0\" }"),
            Json(group["Estimated"]));
    }

    [Fact]
    public void TheChildCountGroupsByTheParentId()
    {
        var parent = AgentRunId.Create();
        var stages = MongoRunSearch.ChildCountPipeline("tenant-a", [parent]).Render(new RenderArgs<MongoAgentRun>(
            BsonSerializer.LookupSerializer<MongoAgentRun>(), BsonSerializer.SerializerRegistry)).Documents.ToArray();

        Assert.Equal("tenant-a", stages[0]["$match"]["TenantId"].AsString);
        Assert.Contains("ParentRunId", stages[0].ToJson());
        Assert.Equal("$ParentRunId.Value", stages[1]["$group"]["_id"].AsString);
    }
}
