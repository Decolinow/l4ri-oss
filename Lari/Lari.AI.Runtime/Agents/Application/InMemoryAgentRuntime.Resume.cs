using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Conversations.LargeInput;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Pipeline;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Lari.AI.Runtime.Agents.Application;

// Continuing a paused run, and the parents that wait for a delegated one.
public sealed partial class InMemoryAgentRuntime
{
    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> ResumeAsync(
        AgentRunId runId,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run == null) throw new InvalidOperationException("Run not found.");
        if (!AgentRunTransitions.IsPaused(run.State)) throw new InvalidOperationException("Run is not waiting for approval.");
        if (run.ToolCallCheckpoint?.WaitingForDelegation is { } delegationWait)
        {
            // The run resumes by itself when the delegated child finishes (see CompleteResumedRunAsync).
            throw new InvalidOperationException(
                $"Run is waiting for its delegated child run '{delegationWait.ChildRunId.Value}' to finish. It resumes when that run completes.");
        }

        if (!HasResumableTranscript(run))
        {
            // without a session or a transcript held by this instance the paused call cannot be
            // continued. Fail explicitly and keep the run waiting, rather than completing it silently.
            throw new InvalidOperationException(
                "Run cannot be resumed: it has no saved session and no saved transcript (it was paused by an earlier build). The run remains waiting for approval.");
        }

        if (run.ToolCallCheckpoint?.CliPauseCount is not null)
        {
            // A CLI attempt cannot be suspended: it ended at the pause and the decision starts a new attempt on this run.
            await foreach (var evt in ResumeCliRunAsync(run, run.ToolCallCheckpoint, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var checkpoint = run.ToolCallCheckpoint;
        if (run.State == AgentRunState.WaitingForInput && checkpoint?.UserQuestion is { Response: null } openQuestion)
        {
            if (openQuestion.ExpiresAt > DateTimeOffset.UtcNow)
            {
                // No answer yet: the run stays paused and the question is repeated.
                await foreach (var evt in RepeatUserQuestionAsync(run, openQuestion, cancellationToken))
                {
                    yield return evt;
                }

                yield break;
            }

            await ExpireUserQuestionAsync(runId, tenantId, openQuestion.CallId, cancellationToken);
            run = await _runStore.GetAsync(runId, tenantId, cancellationToken) ?? run;
            checkpoint = run.ToolCallCheckpoint;
        }

        if (checkpoint is { WaitingForApprovalCallId: { Length: > 0 } pendingCallId, ApprovalGranted: null })
        {
            // No decision yet: the run stays paused and the approval request is repeated.
            await foreach (var evt in RepeatApprovalRequestAsync(run, checkpoint, pendingCallId, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        // Same run-level budget as RunAsync, less the time the run was already active before it paused; from its own source so a
        // timeout is told apart from a cancellation.
        var activeBefore = checkpoint?.ActiveDuration ?? TimeSpan.Zero;
        using var segment = BeginActiveSegment(runId, activeBefore);
        using var timeoutCts = CreateDurationLimit(activeBefore);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);

        // A resume that is refused before it starts leaves the run waiting, so the agent is checked before the claim.
        var resumeAgent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        var unavailableReason = resumeAgent == null
            ? "the agent no longer exists"
            : !resumeAgent.IsEnabled
                ? "the agent was disabled"
                : !string.IsNullOrWhiteSpace(resumeAgent.TenantId)
                  && !string.Equals(resumeAgent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase)
                    ? "the agent is not available in the tenant of the run"
                    : null;
        if (unavailableReason is null)
        {
            var resumeLimits = await ResolveRunLimitsAsync(resumeAgent!, run.TenantId, cancellationToken);
            ArmDurationLimit(timeoutCts, resumeLimits.MaxExecutionDuration, activeBefore);
        }
        else
        {
            // A run that cannot continue is ended with the reason instead of staying paused forever and failing the same way each time.
            var ended = await EndRunWithUnavailableAgentAsync(run, unavailableReason);
            if (ended is not null)
            {
                yield return ended;
            }

            yield break;
        }

        // Claim the run before anything runs. Resume and cancel are exclusive: the caller that loses the
        // compare-and-set gets an InvalidOperationException (a conflict). The claim stays outside the supervisor,
        // which would otherwise fail the winner's run when the loser's exception reaches it.
        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None, expectedFrom: run.State);

        var resumeReason = run.State == AgentRunState.WaitingForInput
            ? "Resuming run after the user's response."
            : "Resuming run after approval.";
        var resumeScope = RunLogScope.CreateState(runId.Value, run.SessionId, run.TenantId, run.UserId, run.AgentId.Value);
        var projection = new RootProjection();
        await foreach (var evt in RunLogScope.Wrap(_logger, resumeScope, SuperviseAsync(
            ContinueRunAsync(run, checkpoint, resumeReason, runCts.Token),
            runId,
            run.TenantId,
            cancellationToken,
            runCts.Token)))
        {
            // A delegated child resumed by its own approval is no longer inside its parent's loop, which projected its first
            // events onto the root's stream: the events it produces now (the approved tool's start and result, its answer)
            // are projected here, so the root's history shows them.
            await ProjectResumedChildEventAsync(run, evt, projection);
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(runId, run.TenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>What one resume of a delegated child has already read about its root run.</summary>
    private sealed class RootProjection
    {
        public string? SessionId { get; set; }
        public bool SessionRead { get; set; }
        public bool SequenceRead { get; set; }
    }

    /// <summary>
    /// Mirrors an event of a resumed delegated child onto its root run's stream, the way the delegation loop mirrors the events
    /// of a child it runs: one distinct delivery record (new <see cref="AgentRunEvent.EventId"/>) on the root, numbered from the
    /// root's sequence, with <see cref="AgentRunEvent.SourceRunId"/> naming the run that produced it. Terminal events of the
    /// child are not mirrored (they would end the root's stream), and neither is a run that is not a delegated child.
    /// Publishing is best effort: a failure is logged and does not change the resume.
    /// </summary>
    private async ValueTask ProjectResumedChildEventAsync(AgentRun child, AgentRunEvent childEvent, RootProjection root)
    {
        if (child.RootRunId is not { } rootRunId
            || rootRunId == child.Id
            || child.ParentRunId is null
            || childEvent.RunId != child.Id
            || childEvent.Type is AgentRunEventType.RunCompleted
                or AgentRunEventType.RunFailed
                or AgentRunEventType.RunCancelled
                or AgentRunEventType.BudgetExceeded
                or AgentRunEventType.ContextLimitExceeded)
        {
            return;
        }

        try
        {
            // A child has no session of its own: the copy takes the root's, or the conversation's history would not hold it.
            var sessionId = childEvent.SessionId;
            if (sessionId is null)
            {
                if (!root.SessionRead)
                {
                    root.SessionId = (await _runStore.GetAsync(rootRunId, child.TenantId, CancellationToken.None))?.SessionId;
                    root.SessionRead = true;
                }

                sessionId = root.SessionId;
            }

            // Another process may have numbered the root's events: this process's counter is raised to what the bus holds, once
            // per resume. Later numbers come from this counter, or from the shared allocator when processes number together.
            if (!root.SequenceRead)
            {
                RunSequenceLedger.Default.For(rootRunId).EnsureAtLeast(
                    await _runEventBus.GetLastSequenceAsync(rootRunId, CancellationToken.None));
                root.SequenceRead = true;
            }

            // The root is paused (or owned by another worker), not run by this call: published as a plain delivery record,
            // so a fencing refusal of the root's own lease can never mark this resume as lost.
            await _runEventBus.PublishAsync(
                childEvent with
                {
                    EventId = Guid.CreateVersion7(),
                    RunId = rootRunId,
                    SessionId = sessionId,
                    SourceRunId = childEvent.SourceRunId ?? childEvent.RunId,
                    Sequence = await NextHookSequenceAsync(rootRunId, CancellationToken.None)
                },
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(
                "An event of resumed child run {RunId} was not projected onto root run {RootRunId}: {ErrorType}.",
                child.Id.Value,
                rootRunId.Value,
                ex.GetType().Name);
        }
    }

    /// <summary>
    /// Continues a run that paused for a CLI approval. An undecided approval repeats the request and keeps the run waiting; an
    /// approval that expired ends the run. Otherwise the run is claimed (WaitingForApproval to Running) and a new attempt runs
    /// through the same path as the first one (admission, caps, containment, hold and settlement), with the prompt that tells
    /// the CLI the decision. The attempt may pause again, up to <c>MaxApprovalPausesPerRun</c>.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ResumeCliRunAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A run that waited for a delegated child continues once the child's result is on the checkpoint (it is resumed by
        // the hand-over); there is no approval of its own to check.
        if (checkpoint.CliApprovalId is not { } approvalId)
        {
            await foreach (var evt in ContinueCliRunAsync(run, checkpoint, DelegationResumePrompt(checkpoint), claimed: false, cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var record = await FindCliApprovalAsync(run.TenantId, run.UserId, approvalId, cancellationToken);
        if (record?.State is CliApprovalState.Expired or CliApprovalState.Revoked)
        {
            if (await EndRunAfterCliApprovalLostAsync(run, record.State) is { } lost)
            {
                yield return lost;
            }

            yield break;
        }

        if (checkpoint.ApprovalGranted is null
            && record?.State is CliApprovalState.Approved or CliApprovalState.Rejected or CliApprovalState.Consumed
            && !string.IsNullOrEmpty(checkpoint.WaitingForApprovalCallId))
        {
            // The approval was decided outside the runtime (a decision on the record alone): follow it, so the run does not
            // wait for a decision that already exists.
            await _runStore.TryDecideToolCallAsync(
                run.Id, run.TenantId, checkpoint.WaitingForApprovalCallId, record!.State != CliApprovalState.Rejected, cancellationToken: cancellationToken);
            run = await _runStore.GetAsync(run.Id, run.TenantId, cancellationToken) ?? run;
            checkpoint = run.ToolCallCheckpoint ?? checkpoint;
        }

        if (checkpoint.ApprovalGranted is null)
        {
            // No decision yet: the run stays paused and the approval request is repeated.
            await foreach (var evt in RepeatApprovalRequestAsync(run, checkpoint, checkpoint.WaitingForApprovalCallId ?? approvalId.ToString("D"), cancellationToken))
            {
                yield return evt;
            }

            yield break;
        }

        var summary = record?.Summary ?? "run the operation you asked for";
        var prompt = checkpoint.ApprovalGranted == true
            ? CliApprovalResumeText.Approved(summary)
            : CliApprovalResumeText.Rejected(summary, checkpoint.ApprovalReason);
        await foreach (var evt in ContinueCliRunAsync(run, checkpoint, prompt, claimed: false, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>The prompt for the attempt that follows a delegated child's result: what the child returned for the call that paused the run.</summary>
    private static string DelegationResumePrompt(ToolCallCheckpoint checkpoint)
    {
        var result = checkpoint.CompletedCalls.LastOrDefault()?.Response;
        return string.IsNullOrWhiteSpace(result)
            ? "The delegated agent has finished without a result. Continue with what you were doing."
            : $"The delegated agent has finished. Its result: {result}\n\nContinue with what you were doing.";
    }

    /// <summary>
    /// Starts the new attempt of a paused CLI run. <paramref name="claimed"/> says the caller already moved the run from
    /// WaitingForApproval to Running (the hand-over from a delegated child does); otherwise it is claimed here, so resume and
    /// cancel stay exclusive.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ContinueCliRunAsync(
        AgentRun run,
        ToolCallCheckpoint checkpoint,
        string prompt,
        bool claimed,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _runChannels.Carry(run.Id.Value, run.Channel);
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");
        if (!agent.IsEnabled)
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is disabled.");
        }
        if (!string.IsNullOrWhiteSpace(agent.TenantId)
            && !string.Equals(agent.TenantId, run.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Agent '{agent.Name}' is not available in tenant '{run.TenantId}'.");
        }

        var activeBefore = checkpoint.ActiveDuration ?? TimeSpan.Zero;
        using var segment = BeginActiveSegment(run.Id, activeBefore);
        using var timeoutCts = CreateDurationLimit(activeBefore);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCts.Token);
        ArmDurationLimit(timeoutCts, (await ResolveRunLimitsAsync(agent, run.TenantId, cancellationToken)).MaxExecutionDuration, activeBefore);

        // Resume and cancel are exclusive: the caller that loses the compare-and-set gets an InvalidOperationException.
        if (!claimed)
        {
            await _runStore.UpdateStateAsync(run.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);
        }

        var request = WithDelegationCorrelation(new AgentRunRequest(agent.Id, prompt)
        {
            VersionId = run.VersionId,
            SessionId = run.SessionId,
            UserId = run.UserId,
            TenantId = run.TenantId,
            ExecutionMode = run.ExecutionMode,
            ChatClientNameOverride = run.ResolvedChatClientName,
            ModelIdOverride = run.ResolvedModelId,
            RunId = run.Id.Value,
            AttachmentFileIds = run.AttachmentFileIds,
            MediaReferences = run.MediaReferences,
            AllowsUserQuestions = run.AllowsUserQuestions,
            TemperatureOverride = run.TemperatureOverride,
            BatchProcessing = run.BatchProcessing,
            PermissionCeiling = run.PermissionCeiling,
            RequireApprovalForChanges = run.RequireApprovalForChanges,
            InputOrigin = run.InputOrigin,
            BrandId = run.BrandId ?? checkpoint.BrandId,
            RetainTranscript = checkpoint.RetainTranscript,
            ReasoningEffortOverride = checkpoint.ReasoningEffortOverride,
            AdvisorModel = checkpoint.AdvisorModel,
            AdvisorMaxUses = checkpoint.AdvisorMaxUses
        }, run);
        request = await WithRootConversationAsync(request, run, cancellationToken);

        await foreach (var evt in SuperviseAsync(
            RunCoreAsync(request, runCts.Token, new CliResumeState(checkpoint.CliPauseCount ?? 0)),
            run.Id,
            run.TenantId,
            cancellationToken,
            runCts.Token))
        {
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(run.Id, run.TenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Runs once a resumed run has stopped. A run that paused again has nothing to hand over yet. A run that
    /// finished, when it was a delegated child, hands its result to the parent that waits on it; the link to the
    /// parent is read from the stored run, so no node-local state is involved.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> CompleteResumedRunAsync(
        AgentRunId runId,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var run = await _runStore.GetAsync(runId, tenantId, CancellationToken.None);
        if (run is not null && AgentRunTransitions.IsPaused(run.State))
        {
            // It paused again: the runs that wait for it wait for the same thing now.
            await AlignWaitingAncestorsAsync(run);
            yield break;
        }

        // The stored run carries the link to its parent, and the answer is read back from the child's event log,
        // so this works on any node, not only on the one that started the child.
        if (run?.ParentRunId is not { } parentRunId)
        {
            yield break;
        }

        var (childAnswer, childReason, _, _) = await ReadRunOutcomeAsync(runId);
        await foreach (var evt in ResumeWaitingParentAsync(
            parentRunId,
            runId,
            run.State,
            childAnswer,
            tenantId,
            cancellationToken,
            childRejected: run.State == AgentRunState.Cancelled && childReason == ApprovalRejectedReason))
        {
            yield return evt;
        }
    }

    private const int ParentClaimAttempts = 100;

    private static readonly TimeSpan ParentClaimRetryDelay = TimeSpan.FromMilliseconds(20);

    /// <summary>Gives back the claim <see cref="ResumeWaitingParentAsync"/> made on a parent that is not continued yet.</summary>
    private async ValueTask ReleaseParentClaimAsync(AgentRunId runId, AgentRunState state)
    {
        try
        {
            await _runStore.UpdateStateAsync(runId, state, CancellationToken.None, expectedFrom: AgentRunState.Running);
        }
        catch (InvalidOperationException)
        {
            // Another path ended or resumed the run first, and it is not waiting any more.
        }
    }

    /// <summary>
    /// Hands the result of a finished delegated child to the parent that waits on it, and resumes that parent
    /// with the result as the outcome of its delegation call. The parent is resumed only while it waits on this
    /// child. A parent that is still running takes the result when it records its pause; a parent that no longer
    /// waits on this child, or has ended, has no use for it.
    /// </summary>
    private async IAsyncEnumerable<AgentRunEvent> ResumeWaitingParentAsync(
        AgentRunId parentRunId,
        AgentRunId childRunId,
        AgentRunState childStatus,
        string childAnswer,
        string tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken,
        bool childRejected = false)
    {
        // The child's terminal state is stored before this method runs, and the parent records its pause before it
        // looks at the child's state, so one of the two sides always sees the other. When both do, the conditional
        // transition below lets exactly one of them continue the parent.
        var parent = await _runStore.GetAsync(parentRunId, tenantId, CancellationToken.None);
        if (parent is null || AgentRunTransitions.IsTerminal(parent.State))
        {
            yield break;
        }

        if (!AgentRunTransitions.IsPaused(parent.State))
        {
            // Still running: the parent finds the child's terminal state when it records its pause.
            yield break;
        }

        if (parent.ToolCallCheckpoint is not { } waitingCheckpoint
            || waitingCheckpoint.AllDelegationWaits().All(wait => wait.ChildRunId != childRunId))
        {
            // Waiting on something else, so this result is of no use to it.
            yield break;
        }

        if (!HasResumableTranscript(parent))
        {
            throw new InvalidOperationException(
                $"Run '{parentRunId.Value}' cannot continue with its delegated child's result: it has no saved session and no saved transcript. The run remains waiting.");
        }

        // Same exclusive claim as ResumeAsync, kept outside the supervisor and made before anything is written. A lost claim
        // means the parent's own run, a cancel or an approval got there first, and that side continues it. When the run waits on
        // several children, another child's hand-over may hold the claim for a moment: the claim is tried again while this child is
        // still on the list of the children the run waits on.
        var claimed = false;
        var claimedFrom = parent.State;
        for (var attempt = 0; attempt < ParentClaimAttempts; attempt++)
        {
            if (AgentRunTransitions.IsPaused(parent.State))
            {
                try
                {
                    await _runStore.UpdateStateAsync(
                        parentRunId,
                        AgentRunState.Running,
                        CancellationToken.None,
                        expectedFrom: parent.State);
                    claimedFrom = parent.State;
                    claimed = true;
                    break;
                }
                catch (InvalidOperationException)
                {
                    // Lost: looked at again below.
                }
            }

            await Task.Delay(ParentClaimRetryDelay, CancellationToken.None);
            var current = await _runStore.GetAsync(parentRunId, tenantId, CancellationToken.None);
            if (current?.ToolCallCheckpoint is not { } held
                || AgentRunTransitions.IsTerminal(current.State)
                || held.AllDelegationWaits() is not { Count: > 1 } stillWaiting
                || stillWaiting.All(wait => wait.ChildRunId != childRunId))
            {
                break;
            }

            parent = current;
        }

        if (!claimed)
        {
            yield break;
        }

        // The claim was made on what was read before it: read again, because another hand-over may have changed the checkpoint
        // in between, and fold into what is stored now.
        var claimedParent = await _runStore.GetAsync(parentRunId, tenantId, CancellationToken.None);
        if (claimedParent?.ToolCallCheckpoint is not { } checkpoint
            || checkpoint.AllDelegationWaits().All(wait => wait.ChildRunId != childRunId))
        {
            await ReleaseParentClaimAsync(parentRunId, claimedFrom);
            yield break;
        }

        // The run as it was when it paused: the continuation and the hand-back below expect that state.
        parent = claimedParent with { State = claimedFrom };
        var completedCalls = checkpoint.CompletedCalls.ToList();
        var offersContinuation = (await _agentRegistry.GetAsync(parent.AgentId, tenantId, parent.VersionId, CancellationToken.None))
            ?.AllowDelegationContinuation == true;
        var folded = new List<(ToolCallDelegationWait Wait, AgentRunState Status, bool CutOff)>();
        var stillOpen = new List<ToolCallDelegationWait>();
        foreach (var wait in checkpoint.AllDelegationWaits())
        {
            var status = childStatus;
            var answer = childAnswer;
            var rejected = childRejected;
            if (wait.ChildRunId != childRunId)
            {
                // Another child of the same round: its result is taken now only when it has finished already.
                var other = await _runStore.GetAsync(wait.ChildRunId, tenantId, CancellationToken.None);
                if (other is not null && !AgentRunTransitions.IsTerminal(other.State))
                {
                    stillOpen.Add(wait);
                    continue;
                }

                status = other?.State ?? AgentRunState.Failed;
                var (otherAnswer, otherReason, _, _) = await ReadRunOutcomeAsync(wait.ChildRunId);
                answer = otherAnswer;
                rejected = status == AgentRunState.Cancelled && otherReason == ApprovalRejectedReason;
            }

            var toolName = checkpoint.Calls.FirstOrDefault(call => call.CallId == wait.CallId)?.ToolName ?? string.Empty;
            var (_, _, outcomeCutOff, childUserAnswers) = await ReadRunOutcomeAsync(wait.ChildRunId);
            var childCutOff = status == AgentRunState.Completed && outcomeCutOff;
            // A child that a reviewer's rejection stopped hands its message over as it is, flagged as rejected, so the parent ends
            // with it too instead of asking the model what to do next.
            completedCalls.Add(new ToolCallCheckpointResult(
                wait.CallId,
                toolName,
                rejected ? answer : DescribeDelegationResult(status, answer) + (childCutOff ? CutOffAnswerNote : string.Empty) + childUserAnswers
                    + (offersContinuation ? ContinuationNote(wait.ChildRunId) : string.Empty),
                IsError: status is not AgentRunState.Completed,
                Rejected: rejected));
            folded.Add((wait, status, childCutOff));
        }

        var resumedCheckpoint = checkpoint with
        {
            CompletedCalls = completedCalls,
            WaitingForDelegation = stillOpen.Count > 0 ? stillOpen[0] : null,
            SiblingDelegations = stillOpen.Count > 1 ? stillOpen.Skip(1).ToArray() : null
        };
        // The child's token may already be cancelled, and the parent must still learn the result.
        await SaveCheckpointAsync(parentRunId, resumedCheckpoint, CancellationToken.None);
        foreach (var (wait, status, cutOff) in folded)
        {
            await PublishDelegationFinishedAsync(parent, wait, status, cutOff, CancellationToken.None);
        }

        if (stillOpen.Count > 0)
        {
            // Other children of the round are still open: the run keeps waiting, now for the first of them.
            var next = await _runStore.GetAsync(stillOpen[0].ChildRunId, tenantId, CancellationToken.None);
            await ReleaseParentClaimAsync(
                parentRunId,
                next is not null && AgentRunTransitions.IsPaused(next.State) ? next.State : claimedFrom);
            yield break;
        }

        if (_continuationDispatcher is not null)
        {
            // The parent continues as its own dispatch, with its own lease, heartbeat and token, instead of inside
            // this child's call. The claim only made the checkpoint write exclusive; it is handed back so the
            // dispatched ResumeAsync claims the run itself.
            await _runStore.UpdateStateAsync(
                parentRunId,
                parent.State,
                CancellationToken.None,
                expectedFrom: AgentRunState.Running);
            await _continuationDispatcher.DispatchAsync(parentRunId, tenantId, CancellationToken.None);
            yield break;
        }

        // The parent runs with the child's token, so it has no time limit of its own here. A continuation that
        // fails ends the parent instead of leaving it running. A CLI parent continues with a new attempt.
        await foreach (var evt in SuperviseAsync(
            resumedCheckpoint.CliPauseCount is not null
                ? ContinueCliRunAsync(parent, resumedCheckpoint, DelegationResumePrompt(resumedCheckpoint), claimed: true, cancellationToken)
                : ContinueRunAsync(parent, resumedCheckpoint, "Resuming run after delegated child finished.", cancellationToken),
            parentRunId,
            tenantId,
            cancellationToken,
            cancellationToken))
        {
            yield return evt;
        }

        await foreach (var evt in CompleteResumedRunAsync(parentRunId, tenantId, cancellationToken))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// The pause of a delegation was reported as an unfinished <c>DelegationCompleted</c>; this is the one that says how it
    /// ended, so a screen that follows the parent does not leave the delegation open.
    /// </summary>
    private async ValueTask PublishDelegationFinishedAsync(
        AgentRun parent,
        ToolCallDelegationWait wait,
        AgentRunState childStatus,
        bool cutOff,
        CancellationToken cancellationToken)
    {
        var child = await _runStore.GetAsync(wait.ChildRunId, parent.TenantId, cancellationToken);
        var target = child is null
            ? null
            : await _agentRegistry.GetAsync(child.AgentId, parent.TenantId, child.VersionId, cancellationToken);
        var targetName = target?.Name ?? child?.AgentName;
        await PublishPausedRunEventAsync(
            parent,
            AgentRunEventType.DelegationCompleted,
            $"Delegation to agent '{targetName}' ended with status {childStatus}.",
            new
            {
                toolCallId = wait.CallId,
                targetAgentId = child?.AgentId.Value,
                targetAgentName = targetName,
                toolName = $"delegate_to_{targetName}",
                childRunId = wait.ChildRunId.Value,
                status = childStatus.ToString(),
                isError = childStatus is not AgentRunState.Completed,
                cutOff
            });
    }

    /// <summary>
    /// The answer a run produced, rebuilt from its event log: the text of its own output deltas, up to its first
    /// terminal event. Used when this node did not keep the answer itself. The read is bounded, so a run that has
    /// no terminal event yet cannot hold the caller for ever.
    /// </summary>
    private async ValueTask<string> ReadRunAnswerAsync(AgentRunId runId)
        => (await ReadRunOutcomeAsync(runId)).Answer;

    /// <summary>The reason a delegated run ended because a reviewer rejected a tool call of it (<c>data.reason</c> of its terminal event).</summary>
    internal const string ApprovalRejectedReason = "approval_rejected";

    /// <summary>
    /// <see cref="ReadRunAnswerAsync"/> plus the <c>data.reason</c> of the run's terminal event, so a parent can tell a child that a
    /// reviewer stopped (<see cref="ApprovalRejectedReason"/>) from one that failed or was cancelled by an administrator.
    /// </summary>
    internal async ValueTask<(string Answer, string? Reason, bool CutOff, string UserAnswers)> ReadRunOutcomeAsync(AgentRunId runId)
    {
        var userAnswers = new Dictionary<string, string>(StringComparer.Ordinal);
        string? reason = null;
        var cutOff = false;
        var answer = new System.Text.StringBuilder();
        var applied = new HashSet<Guid>();
        var lastSequence = 0L;

        // Folds one event into the outcome; true once the run's terminal event was read. An event applied before (the live tail
        // repeats what a reload read from the store) is skipped.
        bool Apply(AgentRunEvent evt)
        {
            if (!applied.Add(evt.EventId))
            {
                return false;
            }

            lastSequence = Math.Max(lastSequence, evt.Sequence);
            if (evt.RunId == runId && evt.SourceRunId is null && evt.Type == AgentRunEventType.OutputDeltaProduced)
            {
                answer.Append(evt.Message);
            }

            // Also an answer given to a run further down: its events are repeated on this run's stream.
            if (evt.RunId == runId && evt.Type == AgentRunEventType.ToolCallCompleted
                && AnsweredQuestion(evt) is { } answered)
            {
                userAnswers[answered.CallId] = answered.Result;
            }

            if (evt.RunId == runId && evt.Type is AgentRunEventType.RunCompleted
                or AgentRunEventType.RunFailed
                or AgentRunEventType.RunCancelled
                or AgentRunEventType.BudgetExceeded
                or AgentRunEventType.ContextLimitExceeded)
            {
                cutOff = IsCutOff(evt.FinishReason);
                try
                {
                    var data = System.Text.Json.JsonSerializer.SerializeToElement(evt.Data);
                    if (data.ValueKind == System.Text.Json.JsonValueKind.Object
                        && data.TryGetProperty("reason", out var reasonElement)
                        && reasonElement.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        reason = reasonElement.GetString();
                    }
                }
                catch (Exception exception) when (exception is System.Text.Json.JsonException or NotSupportedException)
                {
                    // A terminal event whose data cannot be read has no reason; the answer is still valid.
                }

                return true;
            }

            return false;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await foreach (var evt in _runEventBus.SubscribeAsync(runId, afterSequence: null, timeout.Token))
            {
                if (evt.Type == AgentRunEventType.HistoryReloadRequired)
                {
                    // The live stream was cut or dropped events under pressure: the answer so far is rebuilt from the durable store, up
                    // to the sequence the bus named (the store may trail the bus by the observer's delay). Without a store the signal is ignored.
                    if (_runEventStore is not null
                        && await ReloadRunOutcomeAsync(runId, evt.Sequence, () => lastSequence, Apply, timeout.Token))
                    {
                        break;
                    }

                    continue;
                }

                if (Apply(evt))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.LogWarning("Reading the answer of run {RunId} from its event log timed out.", runId.Value);
        }

        return (answer.ToString(), reason, cutOff, DescribeUserAnswers(userAnswers.Values));
    }

    // Reads the run's events after what was applied from the durable store until the store reaches throughSequence or a terminal
    // event is read (true), or the token ends (the caller logs the timeout).
    private async ValueTask<bool> ReloadRunOutcomeAsync(
        AgentRunId runId,
        long throughSequence,
        Func<long> lastApplied,
        Func<AgentRunEvent, bool> apply,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var history = await _runEventStore!.GetByRunAsync(runId, lastApplied(), cancellationToken);
            foreach (var stored in history.OrderBy(e => e.Sequence))
            {
                if (apply(stored))
                {
                    return true;
                }
            }

            if (lastApplied() >= throughSequence)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    // The result of a question the user answered, as the asking run published it; null for any other tool result.
    private static (string CallId, string Result)? AnsweredQuestion(AgentRunEvent evt)
    {
        try
        {
            var data = System.Text.Json.JsonSerializer.SerializeToElement(evt.Data);
            if (data.ValueKind != System.Text.Json.JsonValueKind.Object
                || TextOf(data, "toolName") is not { } toolName
                || !toolName.Equals(UserQuestionTool.Name, StringComparison.OrdinalIgnoreCase)
                || TextOf(data, "toolCallId") is not { } callId
                || TextOf(data, "result") is not { } result
                || !result.StartsWith('{'))
            {
                return null;
            }

            using var parsed = System.Text.Json.JsonDocument.Parse(result);
            return TextOf(parsed.RootElement, "status") == UserQuestionRules.StatusName(UserQuestionStatus.Answered)
                ? (callId, result)
                : null;
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }

        static string? TextOf(System.Text.Json.JsonElement element, string property)
            => element.TryGetProperty(property, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
    }

    // What the parent is told about the questions its delegated agent put to the user: without it the parent only sees the
    // child's answer and may ask the same thing again.
    private static string DescribeUserAnswers(IReadOnlyCollection<string> results)
        => results.Count == 0
            ? string.Empty
            : "\n\n[While doing this task the delegated agent asked the user, and the user answered: "
                + string.Join(" ", results) + " Do not ask the same question again.]";

    private static string ContinuationNote(AgentRunId childRunId)
        => $"\n\n[childRunId: {childRunId.Value}. To give this agent a follow-up that builds on what it already did, call {DelegateAIFunction.ContinueName} with this id.]";

    /// <summary>The result a parent receives for its delegation call once the child has finished.</summary>
    private static string DescribeDelegationResult(AgentRunState status, string answer)
    {
        if (status == AgentRunState.Completed)
        {
            return answer;
        }

        return string.IsNullOrEmpty(answer)
            ? $"Delegation ended with status {status}."
            : $"Delegation ended with status {status}. {answer}";
    }

    /// <summary>
    /// Ends a run that is waiting for an approval or an answer as <c>Cancelled</c>. The paused call is dropped:
    /// the checkpoint, the decisions held for it and the transcript kept for it are discarded, so the
    /// run cannot be approved, answered or resumed afterwards.
    /// </summary>
    public async Task CancelWaitingRunAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var run = await _runStore.GetAsync(runId, tenantId, cancellationToken);
        if (run == null) throw new InvalidOperationException("Run not found.");
        if (!AgentRunTransitions.IsPaused(run.State)) throw new InvalidOperationException("Run is not waiting for approval.");

        _runChannels.Carry(run.Id.Value, run.Channel);
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken)
            ?? throw new InvalidOperationException("Agent not found.");

        // Claim the run before anything is removed or written: an approval that resumes it at the same time
        // wins or loses here, never both.
        await _runStore.UpdateStateAsync(runId, AgentRunState.Running, CancellationToken.None, expectedFrom: run.State);

        // A run that waits on a CLI approval takes the approval with it: a later decision on it is refused.
        if (run.ToolCallCheckpoint?.CliApprovalId is { } cliApprovalId && _cliApprovals is not null)
        {
            await _cliApprovals.RevokeAsync(cliApprovalId, run.TenantId, "run-cancelled", CancellationToken.None);
        }

        // FinishAsync records a result for every call of the paused round and then drops the checkpoint.
        await FinishAsync(
            runId,
            run.TenantId,
            AgentRunState.Cancelled,
            AgentRunEventType.RunCancelled,
            $"Run cancelled for agent '{agent.Name}' while waiting for {(run.State == AgentRunState.WaitingForInput ? "an answer" : "approval")}.",
            $"Cancellation requested while waiting for {(run.State == AgentRunState.WaitingForInput ? "an answer" : "approval")}");

        // The delegated children this run still waits on have nobody left to answer or approve for them, so they end too (every
        // child of a round that ran several delegations together, not only the first).
        foreach (var abandoned in run.ToolCallCheckpoint?.AllDelegationWaits() ?? [])
        {
            var child = await _runStore.GetAsync(abandoned.ChildRunId, tenantId, CancellationToken.None);
            if (child is not null && AgentRunTransitions.IsPaused(child.State))
            {
                try
                {
                    await CancelWaitingRunAsync(child.Id, tenantId, CancellationToken.None);
                }
                catch (InvalidOperationException)
                {
                    // Another call ended or resumed the child first.
                }
            }
        }

        if (run.ParentRunId is { } parentRunId)
        {
            // The parent waits on this run: it resumes with the cancellation as the outcome of its delegation call.
            await foreach (var _ in ResumeWaitingParentAsync(
                parentRunId,
                runId,
                AgentRunState.Cancelled,
                await ReadRunAnswerAsync(runId),
                run.TenantId,
                CancellationToken.None))
            {
            }
        }
    }
}
