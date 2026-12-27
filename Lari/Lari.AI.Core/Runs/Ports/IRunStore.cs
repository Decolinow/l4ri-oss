using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>Stores runs and their steps.</summary>
public interface IRunStore
{
    /// <summary>Stores a new run.</summary>
    ValueTask CreateAsync(AgentRun run, CancellationToken cancellationToken = default);
    /// <summary>Returns the run when it belongs to <paramref name="tenantId"/>. Another tenant's run reads as absent.</summary>
    ValueTask<AgentRun?> GetAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears <see cref="AgentRun.UserName"/> from the runs of <paramref name="userId"/> in the tenant, for the erasure of that
    /// person's data. Returns how many changed. The default does nothing, for a store that keeps no name; a decorator must forward it.
    /// </summary>
    ValueTask<long> ForgetActorNameAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0L);

    /// <summary>
    /// Searches the run history of one tenant (see <see cref="RunSearchQuery"/>): every filter is optional and AND-combined, the page is
    /// ordered by <see cref="RunSearchQuery.Sort"/> with the creation time and the run id as tie-breakers, and it continues after
    /// <see cref="RunSearchQuery.Cursor"/> (keyset paging: no row is skipped or repeated when runs arrive between pages). The store
    /// asks for one row more than the limit to know whether another page exists. Another tenant's runs are never returned. A required
    /// member: a store that cannot answer must not compile, and a decorator must forward it.
    /// </summary>
    ValueTask<RunSearchPage> SearchAsync(RunSearchQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The agents and the owners that have runs in a window, with their run counts (grouped by the store), for the filter controls of the run
    /// history; see <see cref="RunFilterChoicesQuery"/>. Another tenant's runs are never counted. A required member.
    /// </summary>
    ValueTask<RunFilterChoices> GetFilterChoicesAsync(RunFilterChoicesQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many delegated child runs (direct children: <see cref="AgentRun.ParentRunId"/>) each of <paramref name="parentRunIds"/> has, in
    /// one grouped query. A parent without children is absent from the result. Another tenant's runs are never counted. A required member.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, int>> CountChildRunsAsync(
        string tenantId,
        IReadOnlyCollection<AgentRunId> parentRunIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists runs of one tenant currently in <paramref name="state"/>, newest first with a stable run-id tie-breaker,
    /// including delegated child runs (an approval is decided on the child that asks). <paramref name="userId"/> restricts the
    /// result to one owner; null lists every owner of the tenant and is for administrators only. Another tenant's runs are never
    /// returned. A default interface member that returns no runs: a store that supports the approvals inbox overrides it, and a
    /// decorator must forward it.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRun>> ListByStateAsync(
        string tenantId,
        AgentRunState state,
        string? userId,
        int limit,
        int offset = 0,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<AgentRun>>([]);

    /// <summary>
    /// Counts the runs of <paramref name="tenantId"/> that wait for a tool-call decision: state <see cref="AgentRunState.WaitingForApproval"/>
    /// whose <see cref="ToolCallCheckpoint.WaitingForApprovalCallId"/> is set and <see cref="ToolCallCheckpoint.ApprovalGranted"/> is null.
    /// That is exactly what the approvals inbox lists (a run whose call was decided keeps its checkpoint until the resume picks it up and
    /// is not counted), delegated child runs included. Another tenant's runs are never counted. A required member: a store that cannot
    /// answer must not compile, and a decorator must forward it.
    /// </summary>
    ValueTask<int> CountPendingApprovalsAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the unfinished runs of every tenant by state, and the pending approvals, for the <c>lari.runs.active</c> and
    /// <c>lari.approval.pending</c> gauges. A default interface member that returns null (the gauges stay empty): a store that supports
    /// it overrides it, and a decorator must forward it.
    /// </summary>
    ValueTask<RunActivityCounts?> CountActivityAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<RunActivityCounts?>(null);

    /// <summary>
    /// When each agent of the tenant last ran and how many of its runs started since <paramref name="since"/>, by agent id.
    /// Only agents with a run kept are listed. Null when the store cannot tell.
    /// </summary>
    ValueTask<IReadOnlyDictionary<Guid, AgentRunUsage>?> SummarizeAgentUsageAsync(
        string tenantId, DateTimeOffset since, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyDictionary<Guid, AgentRunUsage>?>(null);

    /// <summary>Appends a step to the run.</summary>
    ValueTask AppendStepAsync(RunStep step, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the run to <see cref="RunCompletion.FinalState"/>. Implementations reject a transition that
    /// <see cref="AgentRunTransitions.CanTransition"/> does not allow with <see cref="InvalidOperationException"/>.
    /// Re-applying the state the run already has is a no-op, and a missing run is ignored.
    /// </summary>
    ValueTask CompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves the run to <paramref name="state"/> under the same rules as <see cref="CompleteAsync"/>.
    /// When <paramref name="expectedFrom"/> is provided, the move is a compare-and-set: the run must currently
    /// be in that state, otherwise the call is refused with <see cref="InvalidOperationException"/> and nothing
    /// changes, even when the run already is in <paramref name="state"/>. A null value applies no precondition.
    /// </summary>
    /// <remarks>
    /// <paramref name="expectedFrom"/> is declared last so that existing callers, which pass the cancellation
    /// token positionally, keep compiling unchanged.
    /// </remarks>
    ValueTask UpdateStateAsync(
        AgentRunId runId,
        AgentRunState state,
        CancellationToken cancellationToken = default,
        AgentRunState? expectedFrom = null);

    /// <summary>
    /// Persists the provider/model and execution mode selected for a run so a
    /// later worker can rebuild the same request during continuation.
    /// </summary>
    ValueTask SetExecutionConfigurationAsync(
        AgentRunId runId,
        AgentRunExecutionMode executionMode,
        string? resolvedChatClientName,
        string? resolvedModelId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the brand the host pinned a run to, for a run whose record was created before the runtime knew it. The default does nothing:
    /// a store that does not override it never matches the brand filter of <see cref="RunSearchQuery"/> for those runs.
    /// </summary>
    ValueTask SetBrandAsync(AgentRunId runId, string brandId, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>
    /// Stores or clears the in-flight model tool round. This is part of the
    /// run's durable continuation state, not a process-local approval cache.
    /// </summary>
    ValueTask SetToolCallCheckpointAsync(
        AgentRunId runId,
        ToolCallCheckpoint? checkpoint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Narrows <see cref="AgentRun.PermissionCeiling"/> to what it and <paramref name="ceiling"/> both allow, as one atomic step, so a
    /// ceiling is never widened by a concurrent write (see <see cref="Identity.Domain.PermissionCeilings"/>). A missing run is ignored
    /// (<c>true</c>).
    /// </summary>
    /// <remarks>A default member that stores nothing and answers <c>false</c>, so a decision that needs the limit is refused over a
    /// store that cannot keep it. The shipped stores override it, and a decorator must forward it.</remarks>
    ValueTask<bool> TryNarrowPermissionCeilingAsync(
        AgentRunId runId,
        string tenantId,
        IReadOnlyList<string> ceiling,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(false);

    /// <summary>
    /// Records that the worker holding the run's coordination lease is still alive. Called when the
    /// lease is acquired and after every successful renewal. A missing run is ignored.
    /// </summary>
    ValueTask RecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the heartbeat as <see cref="RecordHeartbeatAsync"/> does, on behalf of the worker that holds the run's lease
    /// under <paramref name="fencingToken"/> (see <see cref="RunFencing"/>), and raises <see cref="AgentRun.FencingToken"/>
    /// to it. When the store already holds a higher token, nothing changes and the result is <c>false</c>: the worker was
    /// replaced and must stop. The check and the write are one atomic step. A missing run is ignored (<c>true</c>), and
    /// token <see cref="RunFencing.Unfenced"/> (0) never fails and does not change the stored token.
    /// </summary>
    /// <remarks>
    /// A default interface member: a store that does not implement fencing records the heartbeat and returns <c>true</c>. A
    /// decorator around a store must override it, <see cref="TryCompleteAsync"/> and forward the call, or the fencing of
    /// the inner store is bypassed.
    /// </remarks>
    async ValueTask<bool> TryRecordHeartbeatAsync(
        AgentRunId runId,
        DateTimeOffset heartbeatAt,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        await RecordHeartbeatAsync(runId, heartbeatAt, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ends the run as <see cref="CompleteAsync"/> does, unless the store already holds a fencing token higher than
    /// <see cref="RunCompletion.FencingToken"/> (see <see cref="RunFencing"/>): then the run is left as it is and the
    /// result is <c>false</c>. On success the stored token is raised to the completion's. The check and the transition
    /// are one atomic step. An illegal transition still throws <see cref="InvalidOperationException"/>, as in
    /// <see cref="CompleteAsync"/>; the fencing check is made first, so a stale worker is refused rather than thrown at.
    /// </summary>
    async ValueTask<bool> TryCompleteAsync(RunCompletion completion, CancellationToken cancellationToken = default)
    {
        await CompleteAsync(completion, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Atomically records a decision for the currently pending tool call. A
    /// false result means the run no longer has that exact pending approval.
    /// </summary>
    ValueTask<bool> TryDecideToolCallAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        bool approved,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a decision as <see cref="TryDecideToolCallAsync"/> does, together with who took it and the statements made
    /// with it, so a run resumed at any moment sees all of them or none. A false result means nothing was recorded.
    /// </summary>
    /// <remarks>
    /// A default interface member: it records the decision and then writes the approver and the statements to the
    /// checkpoint in a second step. A run resumed between the two sees the decision without them, so a call that needs
    /// statements does not run, and the second write is not atomic. A durable store should override it with one
    /// compare-and-set, and a decorator must forward it, or the atomic write of the inner store is bypassed.
    /// </remarks>
    async ValueTask<bool> TryRecordToolCallDecisionAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        ToolCallDecision decision,
        CancellationToken cancellationToken = default)
    {
        if (!await TryDecideToolCallAsync(runId, tenantId, toolCallId, decision.Approved, decision.Reason, cancellationToken)
                .ConfigureAwait(false))
        {
            return false;
        }

        // Written only while the checkpoint is still the decided one: a later pause of the run must not receive them.
        var run = await GetAsync(runId, tenantId, cancellationToken).ConfigureAwait(false);
        if (run?.ToolCallCheckpoint is { } checkpoint
            && string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal)
            && checkpoint.ApprovalGranted == decision.Approved)
        {
            await SetToolCallCheckpointAsync(
                runId,
                checkpoint with { ApprovalDecidedBy = decision.DecidedBy, ApprovalValues = decision.Values },
                cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Whether the store records answers to user questions: it overrides <see cref="TryRecordUserQuestionResponseAsync"/>,
    /// <see cref="ListByStateAsync"/> and <see cref="CountActivityAsync"/> (optional) and round-trips <see cref="ToolCallCheckpoint.UserQuestion"/>
    /// and <see cref="AgentRun.AllowsUserQuestions"/>. A runtime offers no question tool over a store that answers false, the default.
    /// A decorator must forward it.
    /// </summary>
    bool SupportsUserQuestions => false;

    /// <summary>
    /// Atomically records <paramref name="response"/> for the question <paramref name="toolCallId"/> of a run in
    /// <see cref="AgentRunState.WaitingForInput"/> that has no response yet: the first response wins. False when the run no longer
    /// waits for that exact question, or belongs to another tenant.
    /// </summary>
    ValueTask<bool> TryRecordUserQuestionResponseAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        UserQuestionResponse response,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(false);

    /// <summary>
    /// Returns at most <paramref name="limit"/> runs in <paramref name="state"/>, across all tenants,
    /// whose last heartbeat is before <paramref name="heartbeatBefore"/>. A run without a heartbeat is
    /// stale when it was created before that instant. Results are ordered by run id ascending and only
    /// runs with an id greater than <paramref name="afterRunId"/> are returned, so callers page through
    /// the whole candidate set by passing the last returned id as the next cursor.
    /// Intended for internal reconciliation jobs (e.g. abandoned-run recovery), not for tenant-scoped API responses.
    /// </summary>
    ValueTask<IReadOnlyList<AgentRun>> ListStaleByStateAsync(
        AgentRunState state,
        DateTimeOffset heartbeatBefore,
        AgentRunId? afterRunId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every run of <paramref name="sessionId"/> in <paramref name="tenantId"/> (the run record holds the input and the output text).
    /// Used when a conversation is deleted; the usage ledger that bills the runs is a separate store and is not touched.
    /// </summary>
    /// <returns>The number of runs removed.</returns>
    /// <remarks>A default member that removes nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<int> DeleteBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>
    /// Deletes the listed runs of the tenant and their delegated child runs (a turn that was discarded) and returns how many were removed.
    /// First-party stores implement it; the default removes nothing.
    /// </summary>
    ValueTask<int> DeleteByRunsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>
    /// The ids of the runs of <paramref name="sessionId"/> in <paramref name="tenantId"/>, with the delegated child runs of those runs.
    /// Used when a conversation is deleted, to remove what other stores keep per run (steps, checkpoints, artifact records).
    /// </summary>
    /// <remarks>A default member that lists nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<IReadOnlyList<AgentRunId>> ListRunIdsBySessionAsync(string tenantId, string sessionId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<AgentRunId>>([]);

    /// <summary>
    /// Removes at most <paramref name="batchSize"/> runs that reached a terminal state before <paramref name="cutoff"/>; active runs are never removed.
    /// The retention cleanup calls it until it returns less than the batch size.
    /// </summary>
    /// <returns>The number of runs removed.</returns>
    /// <remarks>A default member that removes nothing; the shipped stores override it.</remarks>
    ValueTask<int> DeleteTerminalOlderThanAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>
    /// At most <paramref name="batchSize"/> of the runs <see cref="DeleteTerminalOlderThanAsync(DateTimeOffset, int, CancellationToken)"/> would
    /// remove, of <paramref name="tenantId"/> or of every tenant when it is <c>null</c>. The retention cleanup lists them to remove what other
    /// stores keep per run, then removes them with <see cref="DeleteTerminalByIdsAsync"/>.
    /// </summary>
    /// <remarks>
    /// The default returns <c>null</c> (not supported): the cleanup then removes the runs only. The shipped stores override it, together with
    /// <see cref="DeleteTerminalByIdsAsync"/>; a store that overrides one must override both.
    /// </remarks>
    ValueTask<IReadOnlyList<ExpiredRun>?> ListTerminalOlderThanAsync(string? tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<ExpiredRun>?>(null);

    /// <summary>
    /// Removes exactly the listed runs of <paramref name="tenantId"/> that are in a terminal state, and returns how many were removed. Unlike
    /// <see cref="DeleteByRunsAsync"/> it does not take the child runs with them: a child that is still active or recent stays.
    /// </summary>
    ValueTask<int> DeleteTerminalByIdsAsync(string tenantId, IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>The same removal as the overload without a tenant, limited to the runs of <paramref name="tenantId"/>.</summary>
    /// <returns>The number of runs removed.</returns>
    /// <remarks>A default member that removes nothing; the shipped stores override it.</remarks>
    ValueTask<int> DeleteTerminalOlderThanAsync(string tenantId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);
}

/// <summary>A finished run past its retention, with the tenant it belongs to.</summary>
public readonly record struct ExpiredRun(string TenantId, AgentRunId RunId);

/// <summary>How much an agent has been used.</summary>
public sealed record AgentRunUsage(DateTimeOffset LastRunAt, int RunsSince);
