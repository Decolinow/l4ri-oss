using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.Samples.LongTask;

/// <summary>The baseline of the benchmark: runs the goal of a case as one run of one agent, with the same tools and model.</summary>
public sealed class SingleAgentEvalDriver(IAgentRuntime runtime, AgentDefinition agent, string tenantId, string userId) : IEvalRunDriver
{
    private readonly Dictionary<string, IReadOnlyList<EvalEvent>> _events = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        var id = runId.ToString();
        var events = new List<EvalEvent>();
        var request = new AgentRunRequest(agent.Id, input)
        {
            RunId = runId,
            TenantId = tenantId,
            UserId = userId,
            AllowsUserQuestions = allowsQuestions
        };
        await foreach (var runEvent in runtime.RunAsync(request, cancellationToken))
        {
            events.Add(new EvalEvent(
                runEvent.Type.ToString(), id, null, runEvent.AgentName, runEvent.Sequence,
                JsonSerializer.SerializeToElement(runEvent.Data, JsonSerializerOptions.Web)));
        }

        // A run that stopped without saying how did not complete.
        if (!events.Exists(e => e.Type is "RunCompleted" or "RunFailed" or "RunCancelled"))
        {
            events.Add(new EvalEvent("RunFailed", id, null, null, long.MaxValue, default));
        }

        _events[id] = events;
        return new EvalRunStart(200, id, sessionId ?? id, null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken) => Task.FromResult(_events[runId]);

    /// <inheritdoc />
    public Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalAgentInfo>>([]);

    /// <inheritdoc />
    public Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken) => Task.FromResult(404);

    /// <inheritdoc />
    public Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken) => Task.FromResult(404);

    /// <inheritdoc />
    public Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken) => Task.FromResult(new EvalHistory(404, "", ""));

    /// <inheritdoc />
    public Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken) => Task.CompletedTask;
}
