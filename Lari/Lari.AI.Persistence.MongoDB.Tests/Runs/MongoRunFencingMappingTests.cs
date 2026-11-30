using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Runs;

/// <summary>
/// Offline checks of the run fencing mapping of the MongoDB adapters: the stored shape and the filter and update documents the
/// stores send. They render the documents without a server, so they prove the shape, not the atomic behavior on a real
/// MongoDB (the durable contract tests in <c>Lari.AI.Persistence.Integration.Tests</c> do, and need a connection variable).
/// </summary>
public sealed class MongoRunFencingMappingTests
{
    private static BsonValue Render<T>(UpdateDefinition<T> update)
    {
        LariMongoSerialization.Configure();
        var registry = BsonSerializer.SerializerRegistry;
        return update.Render(new RenderArgs<T>(registry.GetSerializer<T>(), registry));
    }

    private static BsonDocument Render<T>(FilterDefinition<T> filter)
    {
        LariMongoSerialization.Configure();
        var registry = BsonSerializer.SerializerRegistry;
        return filter.Render(new RenderArgs<T>(registry.GetSerializer<T>(), registry));
    }

    [Fact]
    public void A_checkpoint_keeps_its_fencing_token_through_bson_and_a_document_without_one_reads_as_zero()
    {
        LariMongoSerialization.Configure();
        var checkpoint = new AgentRunCheckpoint(AgentRunId.Create(), AgentRunState.Running, 4, DateTimeOffset.UtcNow)
        {
            FencingToken = 7
        };

        var document = checkpoint.ToBsonDocument();
        Assert.Equal(7, document["FencingToken"].AsInt64);
        Assert.Equal(7, BsonSerializer.Deserialize<AgentRunCheckpoint>(document).FencingToken);

        document.Remove("FencingToken");
        Assert.Equal(0, BsonSerializer.Deserialize<AgentRunCheckpoint>(document).FencingToken);
    }

    [Fact]
    public void The_fenced_upsert_is_one_pipeline_stage_that_keeps_the_stored_document_when_its_token_is_higher()
    {
        var checkpoint = new AgentRunCheckpoint(AgentRunId.Create(), AgentRunState.Running, 4, DateTimeOffset.UtcNow)
        {
            LastMessage = "$not a field path",
            FencingToken = 5
        };

        var rendered = Render(MongoRunCheckpointStore.BuildFencedUpsert(checkpoint));

        var stages = Assert.IsType<BsonArray>(rendered);
        var stage = Assert.Single(stages).AsBsonDocument;
        var cond = stage["$replaceWith"]["$cond"].AsBsonDocument;
        // Replaced when the write is unfenced or its token is not lower than the stored one (0 when the field is absent).
        var condition = cond["if"]["$or"].AsBsonArray;
        Assert.Equal(new BsonDocument("$eq", new BsonArray { 5L, 0L }), condition[0].AsBsonDocument);
        Assert.Equal(5L, condition[1]["$lte"][1].AsInt64);
        Assert.Equal("$FencingToken", condition[1]["$lte"][0]["$ifNull"][0].AsString);
        // Otherwise the stored document stays as it is.
        Assert.Equal("$$ROOT", cond["else"].AsString);
        // The replacement keeps _id, carries the raised token and wraps every value in $literal.
        var merged = cond["then"]["$mergeObjects"].AsBsonArray;
        Assert.Equal("$_id", merged[0]["_id"].AsString);
        var fields = merged[1].AsBsonDocument;
        Assert.Equal("$not a field path", fields["LastMessage"]["$literal"].AsString);
        Assert.Equal(4L, fields["LastSequence"]["$literal"].AsInt64);
        Assert.True(fields["FencingToken"].AsBsonDocument.Contains("$max"));
        Assert.DoesNotContain(fields.Names, name => name == "_id");
    }

    [Fact]
    public void The_run_fence_admits_a_document_whose_stored_token_is_not_higher_including_one_without_the_field()
    {
        var filter = Render(MongoRunStore.FenceAdmits(5));

        // A negated comparison, so a document written before fencing existed (no field) matches too.
        Assert.Equal(new BsonDocument("FencingToken", new BsonDocument("$not", new BsonDocument("$gt", 5L))), filter);
    }

    [Fact]
    public void A_run_document_maps_its_fencing_token_both_ways()
    {
        LariMongoSerialization.Configure();
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Running, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            FencingToken = 9
        };

        var document = MongoAgentRun.FromAgentRun(run);

        Assert.Equal(9, document.FencingToken);
        Assert.Equal(9, document.ToAgentRun().FencingToken);
    }
}
