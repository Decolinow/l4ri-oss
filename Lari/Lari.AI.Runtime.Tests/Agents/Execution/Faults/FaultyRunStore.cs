using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// Each member consults the plan first (<c>plan.Check(nameof(Member), token)</c>), then delegates to the inner store.
/// </summary>
internal sealed class FaultyRunStore(IRunStore inner, FaultPlan plan) : IRunStore
{
    /// <summary>Runs after a recorded decision, before the caller of the decision gets control back.</summary>
    public Func<Task>? AfterDecision { get; set; }

    private async ValueTask<bool> ThenAsync(ValueTask<bool> decision)
    {
        var recorded = await decision;
        if (recorded && AfterDecision is { } hook)
        {
            AfterDecision = null;
            await hook();
        }

        return recorded;
    }

    public ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(CreateAsync), cancellationToken);
        return inner.CreateAsync(run, cancellationToken);
    }

    public ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(GetAsync), cancellationToken);
        return inner.GetAsync(runId, tenantId, cancellationToken);
    }

    public ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(SearchAsync), cancellationToken);
        return inner.SearchAsync(query, cancellationToken);
    }

    public ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default)
        => inner.GetFilterChoicesAsync(query, cancellationToken);

    public ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId, IReadOnlyCollection<AgentRunId> parentRunIds, CancellationToken cancellationToken = default)
        => inner.CountChildRunsAsync(tenantId, parentRunIds, cancellationToken);

    public ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.CountPendingApprovalsAsync(tenantId, cancellationToken);

    public ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId, AgentRunState state, string? userId, int limit, int offset = 0, CancellationToken cancellationToken = default)
        => inner.ListByStateAsync(tenantId, state, userId, limit, offset, cancellationToken);

    public ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(AppendStepAsync), cancellationToken);
        return inner.AppendStepAsync(step, cancellationToken);
    }

    public ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(CompleteAsync), cancellationToken);
        return inner.CompleteAsync(completion, cancellationToken);
    }

    public ValueTask UpdateStateAsync(
        AgentRunId runId,
        AgentRunState state,
        CancellationToken cancellationToken = default,
        AgentRunState? expectedFrom = null)
    {
        plan.Check(nameof(UpdateStateAsync), cancellationToken);
        return inner.UpdateStateAsync(runId, state, cancellationToken, expectedFrom);
    }

    public ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId,
        AgentRunExecutionMode executionMode,
        string? resolvedChatClientName,
        string? resolvedModelId,
        CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(SetExecutionConfigurationAsync), cancellationToken);
        return inner.SetExecutionConfigurationAsync(runId, executionMode, resolvedChatClientName, resolvedModelId, cancellationToken);
    }

    public ValueTask SetToolCallCheckpointAsync(
        AgentRunId runId,
        ToolCallCheckpoint? checkpoint,
        CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(SetToolCallCheckpointAsync), cancellationToken);
        return inner.SetToolCallCheckpointAsync(runId, checkpoint, cancellationToken);
    }

    public ValueTask RecordHeartbeatAsync(AgentRunId runId, DateTimeOffset heartbeatAt, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(RecordHeartbeatAsync), cancellationToken);
        return inner.RecordHeartbeatAsync(runId, heartbeatAt, cancellationToken);
    }

    public bool SupportsUserQuestions => inner.SupportsUserQuestions;

    public ValueTask<bool> TryRecordUserQuestionResponseAsync(
        AgentRunId runId, string tenantId, string toolCallId, UserQuestionResponse response, CancellationToken cancellationToken = default)
        => inner.TryRecordUserQuestionResponseAsync(runId, tenantId, toolCallId, response, cancellationToken);

    public ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(TryDecideToolCallAsync), cancellationToken);
        return ThenAsync(inner.TryDecideToolCallAsync(runId, tenantId, toolCallId, approved, reason, cancellationToken));
    }

    public ValueTask<bool> TryRecordToolCallDecisionAsync(
        AgentRunId runId, string tenantId, string toolCallId, ToolCallDecision decision,
        CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(TryDecideToolCallAsync), cancellationToken);
        return ThenAsync(inner.TryRecordToolCallDecisionAsync(runId, tenantId, toolCallId, decision, cancellationToken));
    }

    public ValueTask<bool> TryNarrowPermissionCeilingAsync(
        AgentRunId runId, string tenantId, IReadOnlyList<string> ceiling, CancellationToken cancellationToken = default)
        => inner.TryNarrowPermissionCeilingAsync(runId, tenantId, ceiling, cancellationToken);

    public ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state,
        DateTimeOffset heartbeatBefore,
        AgentRunId? afterRunId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(ListStaleByStateAsync), cancellationToken);
        return inner.ListStaleByStateAsync(state, heartbeatBefore, afterRunId, limit, cancellationToken);
    }
}
