using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.Samples.ResilientRuns;

/// <summary>
/// The run store of one node: it counts this node's writes and can fail a call on demand, then delegates to the shared
/// store. Reads are not counted.
/// </summary>
internal sealed class NodeRunStore(IRunStore inner, NodeProbe probe) : IRunStore
{
    public ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => inner.ForgetActorNameAsync(tenantId, userId, cancellationToken);

    public ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(CreateAsync));
        return inner.CreateAsync(run, cancellationToken);
    }

    public ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
        => inner.GetAsync(runId, tenantId, cancellationToken);

    public ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default)
        => inner.SearchAsync(query, cancellationToken);

    public ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default)
        => inner.GetFilterChoicesAsync(query, cancellationToken);

    public ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId, IReadOnlyCollection<AgentRunId> parentRunIds, CancellationToken cancellationToken = default)
        => inner.CountChildRunsAsync(tenantId, parentRunIds, cancellationToken);

    public ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.CountPendingApprovalsAsync(tenantId, cancellationToken);

    public ValueTask<RunActivityCounts?> CountActivityAsync(CancellationToken cancellationToken = default)
        => inner.CountActivityAsync(cancellationToken);

    public ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId, AgentRunState state, string? userId, int limit, int offset = 0, CancellationToken cancellationToken = default)
        => inner.ListByStateAsync(tenantId, state, userId, limit, offset, cancellationToken);

    public ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(AppendStepAsync));
        return inner.AppendStepAsync(step, cancellationToken);
    }

    public ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(CompleteAsync));
        return inner.CompleteAsync(completion, cancellationToken);
    }

    // The fenced members are forwarded too: a decorator that left them to the interface defaults would call the unfenced
    // members of the inner store and bypass its fencing.
    public ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(CompleteAsync));
        return inner.TryCompleteAsync(completion, cancellationToken);
    }

    public ValueTask<bool> TryRecordHeartbeatAsync(
        AgentRunId runId, DateTimeOffset heartbeatAt, long fencingToken, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(RecordHeartbeatAsync));
        return inner.TryRecordHeartbeatAsync(runId, heartbeatAt, fencingToken, cancellationToken);
    }

    public ValueTask UpdateStateAsync(
        AgentRunId runId, AgentRunState state, CancellationToken cancellationToken = default, AgentRunState? expectedFrom = null)
    {
        probe.StateWrite(nameof(UpdateStateAsync));
        return inner.UpdateStateAsync(runId, state, cancellationToken, expectedFrom);
    }

    public ValueTask SetBrandAsync(AgentRunId runId, string brandId, CancellationToken cancellationToken = default)
        => inner.SetBrandAsync(runId, brandId, cancellationToken);

    public ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId, AgentRunExecutionMode executionMode, string? resolvedChatClientName, string? resolvedModelId,
        CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(SetExecutionConfigurationAsync));
        return inner.SetExecutionConfigurationAsync(runId, executionMode, resolvedChatClientName, resolvedModelId, cancellationToken);
    }

    public ValueTask SetToolCallCheckpointAsync(AgentRunId runId, ToolCallCheckpoint? checkpoint, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(SetToolCallCheckpointAsync));
        return inner.SetToolCallCheckpointAsync(runId, checkpoint, cancellationToken);
    }

    public ValueTask RecordHeartbeatAsync(AgentRunId runId, DateTimeOffset heartbeatAt, CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(RecordHeartbeatAsync));
        return inner.RecordHeartbeatAsync(runId, heartbeatAt, cancellationToken);
    }

    public bool SupportsUserQuestions => inner.SupportsUserQuestions;

    public ValueTask<bool> TryRecordUserQuestionResponseAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        UserQuestionResponse response,
        CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(TryRecordUserQuestionResponseAsync));
        return inner.TryRecordUserQuestionResponseAsync(runId, tenantId, toolCallId, response, cancellationToken);
    }

    public ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId, string tenantId, string toolCallId, bool approved, string? reason = null,
        CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(TryDecideToolCallAsync));
        return inner.TryDecideToolCallAsync(runId, tenantId, toolCallId, approved, reason, cancellationToken);
    }

    public ValueTask<bool> TryRecordToolCallDecisionAsync(
        AgentRunId runId, string tenantId, string toolCallId, ToolCallDecision decision,
        CancellationToken cancellationToken = default)
    {
        probe.StateWrite(nameof(TryDecideToolCallAsync));
        return inner.TryRecordToolCallDecisionAsync(runId, tenantId, toolCallId, decision, cancellationToken);
    }

    public ValueTask<bool> TryNarrowPermissionCeilingAsync(
        AgentRunId runId, string tenantId, IReadOnlyList<string> ceiling, CancellationToken cancellationToken = default)
        => inner.TryNarrowPermissionCeilingAsync(runId, tenantId, ceiling, cancellationToken);

    public ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state, DateTimeOffset heartbeatBefore, AgentRunId? afterRunId, int limit,
        CancellationToken cancellationToken = default)
        => inner.ListStaleByStateAsync(state, heartbeatBefore, afterRunId, limit, cancellationToken);
}

/// <summary>The event bus of one node: it records what this node published, can fail a publish on demand, and delegates to the shared bus.</summary>
internal sealed class NodeRunEventBus(IRunEventBus inner, NodeProbe probe) : IRunEventBus
{
    public async ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        probe.CheckPublish(runEvent.Type);
        await inner.PublishAsync(runEvent, cancellationToken).ConfigureAwait(false);
        probe.RecordPublished(runEvent);
    }

    public async ValueTask<bool> TryPublishAsync(AgentRunEvent runEvent, long fencingToken, CancellationToken cancellationToken = default)
    {
        probe.CheckPublish(runEvent.Type);
        var accepted = await inner.TryPublishAsync(runEvent, fencingToken, cancellationToken).ConfigureAwait(false);
        if (accepted)
        {
            probe.RecordPublished(runEvent);
        }
        else
        {
            probe.RecordRefused(runEvent);
        }

        return accepted;
    }

    public ValueTask<bool> TryFenceAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken = default)
        => inner.TryFenceAsync(runId, fencingToken, cancellationToken);

    public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
        => inner.SubscribeAsync(runId, afterSequence, cancellationToken);

    public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => inner.GetLastSequenceAsync(runId, cancellationToken);
}

/// <summary>The checkpoint store of one node: it counts this node's upserts.</summary>
internal sealed class NodeCheckpointStore(IRunCheckpointStore inner, NodeProbe probe) : IRunCheckpointStore
{
    public ValueTask UpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        probe.CheckpointWrite();
        return inner.UpsertAsync(checkpoint, cancellationToken);
    }

    public ValueTask<bool> TryUpsertAsync(AgentRunCheckpoint checkpoint, CancellationToken cancellationToken = default)
    {
        probe.CheckpointWrite();
        return inner.TryUpsertAsync(checkpoint, cancellationToken);
    }

    public ValueTask<AgentRunCheckpoint?> GetAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        => inner.GetAsync(runId, cancellationToken);
}

/// <summary>
/// The lock service of one node. It counts the leases this node was granted or refused, and it can freeze the node:
/// while frozen, the renewal of every lease it holds hangs until the caller cancels, which is what a stopped process does to
/// its lease (it is neither renewed nor released). The shared lock underneath is one instance for both nodes.
/// </summary>
internal sealed class NodeLockService(IDistributedLockService inner, NodeProbe probe) : IDistributedLockService
{
    public async Task<IDistributedLockHandle?> AcquireLockAsync(
        string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        var handle = await inner.AcquireLockAsync(resourceKey, expiry, cancellationToken).ConfigureAwait(false);
        probe.LeaseResult(handle is not null, handle?.FencingToken ?? 0);
        return handle is null ? null : new NodeLockHandle(handle, probe);
    }

    private sealed class NodeLockHandle(IDistributedLockHandle handle, NodeProbe probe) : IDistributedLockHandle
    {
        public string ResourceKey => handle.ResourceKey;

        public string OwnerToken => handle.OwnerToken;

        public TimeSpan Expiry => handle.Expiry;

        public long FencingToken => handle.FencingToken;

        public async Task<bool> RenewAsync(CancellationToken cancellationToken = default)
        {
            if (probe.Frozen)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            return await handle.RenewAsync(cancellationToken).ConfigureAwait(false);
        }

        public Task ReleaseAsync(CancellationToken cancellationToken = default) => handle.ReleaseAsync(cancellationToken);

        public void Dispose() => handle.Dispose();

        public ValueTask DisposeAsync() => handle.DisposeAsync();
    }
}
