using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Runs;

/// <summary>Offline checks of the stored shape of a run that waits for the user's answer.</summary>
public sealed class MongoUserQuestionMappingTests
{
    [Fact]
    public void A_pending_question_and_its_response_keep_through_bson()
    {
        LariMongoSerialization.Configure();
        var expiresAt = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.WaitingForInput, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            AllowsUserQuestions = true,
            ToolCallCheckpoint = new ToolCallCheckpoint([new ToolCallCheckpointEntry("call-1", UserQuestionTool.Name, "{}")], [])
            {
                UserQuestion = new PendingUserQuestion(
                    "call-1",
                    [new UserQuestion("Format", "Which one?", true, [new("A", "first") { Preview = "  | A |" }, new("B", null)])],
                    expiresAt)
                {
                    Response = new UserQuestionResponse(UserQuestionStatus.Answered, [new UserQuestionAnswer(["A", "B"], "and C")])
                },
                RootBudget = new RootRunBudgetSnapshot(1, 2, 3, 4) { UserQuestions = 2 }
            }
        };

        var bytes = MongoAgentRun.FromAgentRun(run).ToBson();
        var loaded = BsonSerializer.Deserialize<MongoAgentRun>(bytes).ToAgentRun();

        Assert.Equal(AgentRunState.WaitingForInput, loaded.State);
        Assert.True(loaded.AllowsUserQuestions);
        var pending = loaded.ToolCallCheckpoint!.UserQuestion!;
        Assert.Equal("call-1", pending.CallId);
        Assert.Equal(expiresAt, pending.ExpiresAt);
        var question = Assert.Single(pending.Questions);
        Assert.True(question.MultiSelect);
        Assert.Equal(["A", "B"], question.Options.Select(option => option.Label));
        Assert.Equal(UserQuestionStatus.Answered, pending.Response!.Status);
        Assert.Equal("and C", Assert.Single(pending.Response.Answers).Other);
        Assert.Equal(2, loaded.ToolCallCheckpoint.RootBudget!.UserQuestions);
    }

    [Fact]
    public void A_document_written_before_user_questions_reads_as_not_allowing_them()
    {
        LariMongoSerialization.Configure();
        var run = new AgentRun(
            AgentRunId.Create(), new AgentId(Guid.NewGuid()), new AgentVersionId(Guid.NewGuid()),
            AgentRunState.Running, "input", "tenant-1", DateTimeOffset.UtcNow);
        var document = MongoAgentRun.FromAgentRun(run).ToBsonDocument();
        document.Remove("AllowsUserQuestions");

        Assert.False(BsonSerializer.Deserialize<MongoAgentRun>(document).ToAgentRun().AllowsUserQuestions);
    }
}
