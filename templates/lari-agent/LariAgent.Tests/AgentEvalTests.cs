using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Lari.AI.Runtime.Providers.Recording;
using Xunit;

namespace LariAgent.Tests;

/// <summary>An evaluation: cases with checks, run against the agent. Add cases as the agent grows.</summary>
public sealed class AgentEvalTests
{
    [Fact]
    public async Task Cases_AreClean()
    {
        using var client = new ReplayChatClient(Path.Combine(AppContext.BaseDirectory, "recordings", "sum.jsonl"));
        var host = await AgentHost.CreateAsync(client, "recorded");
        EvalCase[] cases =
        [
            new("sum", "Adds with the tool.", [new EvalStep("What is 2 + 3?")], context =>
            {
                var turn = context.Turns[^1];
                context.Checks.Check("completed", turn.State == "RunCompleted", turn.State);
                context.Checks.Check("answers-five", turn.Output.Contains('5'), turn.Output);
                return Task.CompletedTask;
            })
        ];

        var report = await new EvalRunner(new Driver(host), new NoEvalJudge())
            .RunAsync(cases, new EvalRunOptions { Rounds = 1, Concurrency = 1 }, TestContext.Current.CancellationToken);

        Assert.True(report.Clean, string.Join("; ", report.Results.SelectMany(result => result.Failures)));
    }

    /// <summary>Drives the in-memory runtime for the eval runner; these cases ask no question and keep no session.</summary>
    private sealed class Driver(AgentHost host) : IEvalRunDriver
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
        private readonly Dictionary<string, IReadOnlyList<EvalEvent>> _events = new(StringComparer.Ordinal);

        public async Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken)
        {
            var events = new List<EvalEvent>();
            var request = new AgentRunRequest(host.Agent.Id, input) { TenantId = "default" };
            await foreach (var evt in host.Runtime.RunAsync(request, cancellationToken))
            {
                events.Add(new EvalEvent(
                    evt.Type.ToString(), evt.RunId.Value.ToString(), evt.SourceRunId?.Value.ToString(), evt.AgentName,
                    evt.Sequence, JsonSerializer.SerializeToElement(evt.Data, Web)));
            }

            var runId = events[0].RunId;
            _events[runId] = events;
            return new EvalRunStart(200, runId, sessionId ?? runId, null);
        }

        public Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken)
            => Task.FromResult(_events[runId]);

        public Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<EvalAgentInfo>>([new EvalAgentInfo(host.Agent.Name, true, true)]);

        public Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken)
            => Task.FromResult(404);

        public Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken) => Task.FromResult(404);

        public Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(new EvalHistory(404, "", ""));

        public Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
