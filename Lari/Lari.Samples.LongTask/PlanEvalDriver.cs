using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Runtime.Plans.Scheduling;

namespace Lari.Samples.LongTask;

/// <summary>
/// Runs an eval case as a work plan: plans the goal, approves it (the environment is disposable), sweeps until the plan ends or pauses
/// and answers with the delivered summaries and the plan's cost. A product does this through its HTTP plan API instead.
/// </summary>
public sealed class PlanEvalDriver(
    IPlanPlanner planner, IWorkPlanStore store, PlanScheduler scheduler, string tenantId, string userId, TimeProvider? clock = null)
    : IEvalRunDriver
{
    private readonly Dictionary<string, IReadOnlyList<EvalEvent>> _events = new(StringComparer.Ordinal);

    /// <summary>The limits each plan asks for; <c>null</c> takes the tenant's.</summary>
    public PlanLimits? Limits { get; init; }

    /// <inheritdoc />
    public async Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken)
    {
        var plan = await planner.CreatePlanAsync(new PlanRequest(tenantId, userId, input) { Limits = Limits }, cancellationToken);
        if (plan.Status == WorkPlanStatus.AwaitingApproval)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            plan = await store.TryUpdateAsync(plan.Approve(userId, plan.Version, now), plan.Version, cancellationToken) ?? plan;
        }

        // A draft or a pause needs a person, so the case ends there.
        while (plan.Status is WorkPlanStatus.Running or WorkPlanStatus.Verifying)
        {
            await scheduler.RunOnceAsync(cancellationToken);
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            plan = (await store.GetAsync(tenantId, plan.Id, cancellationToken))!;
        }

        var output = string.Join("\n\n", plan.Tasks.Select(t => $"## {t.Title}\n{t.Outputs?.Summary}"));
        var type = plan.Status == WorkPlanStatus.Completed ? "RunCompleted" : "RunFailed";
        _events[plan.Id] =
        [
            Event("UsageRecorded", plan.Id, 1, new { estimatedCost = plan.SpentUsd }),
            Event(type, plan.Id, 2, new { output })
        ];
        return new EvalRunStart(200, plan.Id, sessionId ?? plan.Id, null);
    }

    private static EvalEvent Event(string type, string runId, long sequence, object data)
        => new(type, runId, null, null, sequence, JsonSerializer.SerializeToElement(data));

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
