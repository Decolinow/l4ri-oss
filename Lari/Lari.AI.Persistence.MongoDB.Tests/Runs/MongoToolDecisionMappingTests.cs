using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Runs;

/// <summary>Offline check of the update that records a decision on a paused tool call.</summary>
public sealed class MongoToolDecisionMappingTests
{
    [Fact]
    public void The_decision_the_approver_and_the_statements_are_one_update()
    {
        LariMongoSerialization.Configure();
        var registry = BsonSerializer.SerializerRegistry;
        var decision = new ToolCallDecision(true, "approver-1")
        {
            Values = new Dictionary<string, string> { ["rightsConfirmed"] = "true" }
        };

        var update = MongoRunStore.BuildDecisionUpdate(decision)
            .Render(new RenderArgs<MongoAgentRun>(registry.GetSerializer<MongoAgentRun>(), registry))
            .AsBsonDocument;

        var set = update["$set"].AsBsonDocument;
        Assert.True(set["ToolCallCheckpoint.ApprovalGranted"].AsBoolean);
        Assert.True(set["ToolCallCheckpoint.ApprovalReason"].IsBsonNull);
        Assert.Equal("approver-1", set["ToolCallCheckpoint.ApprovalDecidedBy"].AsString);
        Assert.Equal("true", set["ToolCallCheckpoint.ApprovalValues"]["rightsConfirmed"].AsString);
    }
}
