using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>An agent with an outcome has its answer reviewed and writes it again until it passes, within MaxAttempts.</summary>
public sealed class AgentOutcomeTests
{
    private sealed class ScriptedEvaluator(params int[] scores) : IOutcomeEvaluator
    {
        public List<OutcomeEvaluationRequest> Requests { get; } = [];

        public Task<OutcomeEvaluation> EvaluateAsync(OutcomeEvaluationRequest request, CancellationToken cancellationToken = default)
        {
            var score = scores[Requests.Count];
            Requests.Add(request);
            return Task.FromResult(new OutcomeEvaluation(
                request.Outcome.Criteria.Select(c => new OutcomeCriterionScore(c.Name, score, "Say the date.")).ToArray(),
                new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }, "scripted", "reviewer"));
        }
    }

    private static async Task<List<AgentRunEvent>> RunAsync(ScriptedChatClient client, ScriptedEvaluator evaluator, AgentOutcome? outcome)
    {
        var agent = AgentDefinitions.CreateDefault("Writer", "Writes.", "You write.") with { Outcome = outcome };
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client),
            runStore: new InMemoryRunStore(),
            outcomeEvaluator: evaluator);
        var events = new List<AgentRunEvent>();
        await foreach (var runEvent in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Write a post.") { TenantId = "t1", UserId = "u1" }, TestContext.Current.CancellationToken))
        {
            events.Add(runEvent);
        }

        return events;
    }

    private static AgentOutcome Rubric(int maxAttempts = 3)
        => new([new OutcomeCriterion("Clear", "Plain words."), new OutcomeCriterion("Dated", "Has the date.")], maxAttempts);

    private static OutcomeReviewRecorded[] Reviews(List<AgentRunEvent> events)
        => events.Where(e => e.Type == AgentRunEventType.OutcomeEvaluated).Select(e => (OutcomeReviewRecorded)e.Data!).ToArray();

    [Fact]
    public async Task AFailedAnswerIsRevisedAndThenPasses()
    {
        var client = new ScriptedChatClient([ScriptedTurn.Text("draft"), ScriptedTurn.Text("final")]);
        var evaluator = new ScriptedEvaluator(4, 9);

        var events = await RunAsync(client, evaluator, Rubric());

        Assert.Equal([false, true], Reviews(events).Select(r => r.Passed));
        Assert.Equal(["draft", "final"], evaluator.Requests.Select(r => r.Deliverable));
        Assert.Contains("Say the date.", client.Requests[1][^1].Text);
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.UsageRecorded && e.Message!.StartsWith("Outcome review call", StringComparison.Ordinal)));
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
    }

    [Fact]
    public async Task TheAttemptLimitEndsTheLoopWithTheLastAnswer()
    {
        var client = new ScriptedChatClient([ScriptedTurn.Text("one"), ScriptedTurn.Text("two")]);

        var events = await RunAsync(client, new ScriptedEvaluator(3, 3), Rubric(maxAttempts: 2));

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal("max_attempts", Reviews(events)[^1].Stopped);
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
    }

    [Fact]
    public async Task WithoutAPassTheBestScoredAnswerIsTheResult()
    {
        var client = new ScriptedChatClient([ScriptedTurn.Text("better"), ScriptedTurn.Text("worse")]);

        var events = await RunAsync(client, new ScriptedEvaluator(6, 3), Rubric(maxAttempts: 2));

        var completed = System.Text.Json.JsonSerializer.Serialize(events[^1].Data);
        Assert.Contains("better", completed, StringComparison.Ordinal);
        Assert.DoesNotContain("worse", completed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEvaluatorThatFails_LeavesTheAnswerMarkedNotReviewed()
    {
        var client = new ScriptedChatClient([ScriptedTurn.Text("only")]);

        // The scripted evaluator has no score left, so the review call throws.
        var events = await RunAsync(client, new ScriptedEvaluator(), Rubric());

        var review = Assert.Single(Reviews(events));
        Assert.False(review.Passed);
        Assert.Equal("evaluator_failed", review.Stopped);
        Assert.Single(client.Requests);
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
    }

    [Fact]
    public async Task WithoutAnOutcomeNothingIsReviewed()
    {
        var evaluator = new ScriptedEvaluator();

        var events = await RunAsync(new ScriptedChatClient([ScriptedTurn.Text("done")]), evaluator, outcome: null);

        Assert.Empty(evaluator.Requests);
        Assert.Empty(Reviews(events));
    }
}
