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

// Decisions on tool calls that wait for a person.
public sealed partial class InMemoryAgentRuntime
{
    /// <inheritdoc />
    public Task ApproveToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
        => ApproveToolAsync(runId, tenantId, toolCallId, decidedBy, null, cancellationToken);

    /// <inheritdoc />
    public async Task ApproveToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? decidedBy,
        IReadOnlyDictionary<string, string>? values,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new ArgumentException("A tool call id is required.", nameof(toolCallId));
        }

        // One read of the run serves every check and the wait metric of this decision.
        var run = await ReadRunForDecisionAsync(runId, tenantId, cancellationToken);
        EnsureDecisionCanBeTaken(run, toolCallId);
        await EnsureApproverIsAllowedAsync(run, toolCallId, decidedBy, cancellationToken);
        await EnsureApprovalValuesAsync(run, toolCallId, values, cancellationToken);
        await EnsureRequesterMayStillRunAsync(run, toolCallId, cancellationToken);
        await DecideCliApprovalAsync(run, tenantId, toolCallId, approve: true, decidedBy!, cancellationToken);
        var waited = ApprovalWait(run);
        if (await _runStore.TryRecordToolCallDecisionAsync(
                runId,
                tenantId,
                toolCallId,
                new ToolCallDecision(true, decidedBy!) { Values = values },
                cancellationToken))
        {
            LariDiagnostics.RecordApprovalDecision(LariDiagnostics.ApprovalOutcomeApproved, waited);
            return;
        }

        // A decision is recorded only through the durable checkpoint. A run without one is not awaiting
        // a decision, so the decision is refused rather than held in this process.
        throw new InvalidOperationException($"Tool call '{toolCallId}' is not awaiting a decision.");
    }

    /// <inheritdoc />
    public async Task RejectToolAsync(
        AgentRunId runId,
        string tenantId,
        string toolCallId,
        string? reason = null,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Lari.AI.Runtime.BackgroundActions.BackgroundActionService.EnsureReasonLength(reason);
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new ArgumentException("A tool call id is required.", nameof(toolCallId));
        }

        var run = await ReadRunForDecisionAsync(runId, tenantId, cancellationToken);
        EnsureDecisionCanBeTaken(run, toolCallId);
        // A rejection runs nothing, so the requester of a privileged call may make it; it only needs a named decider.
        RequireDecider(decidedBy);
        await DecideCliApprovalAsync(run, tenantId, toolCallId, approve: false, decidedBy!, cancellationToken);
        var waited = ApprovalWait(run);
        if (await _runStore.TryRecordToolCallDecisionAsync(
                runId,
                tenantId,
                toolCallId,
                new ToolCallDecision(false, decidedBy!) { Reason = reason },
                cancellationToken))
        {
            LariDiagnostics.RecordApprovalDecision(LariDiagnostics.ApprovalOutcomeRejected, waited);
            return;
        }

        throw new InvalidOperationException($"Tool call '{toolCallId}' is not awaiting a decision.");
    }

    /// <summary>
    /// How long the run has waited for its pending approval, from the checkpoint written when it paused (a resumed round keeps the
    /// first pause's time, so a second approval of the same round measures from the first). Null when it cannot be read; only the
    /// <c>lari.approval.wait_duration</c> metric uses it, so a failed read never blocks the decision.
    /// </summary>
    private static TimeSpan? ApprovalWait(AgentRun? run)
        => run?.ToolCallCheckpoint?.CreatedAt is { } created ? DateTimeOffset.UtcNow - created : null;

    /// <summary>Reads the run once for a tool decision; the checks and the wait metric use this one snapshot.</summary>
    private ValueTask<AgentRun?> ReadRunForDecisionAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken)
        => _runStore.GetAsync(runId, tenantId, cancellationToken);

    /// <summary>
    /// When the run waits on a CLI approval, records the decision on the approval record itself (the one the CLI's repeated
    /// request consumes). A retry after the record was already decided the same way goes on to the checkpoint; an approval that
    /// expired while the run waited ends the run, because nothing can be decided for it any more.
    /// </summary>
    private async ValueTask DecideCliApprovalAsync(
        AgentRun? run, string tenantId, string toolCallId, bool approve, string decidedBy, CancellationToken cancellationToken)
    {
        if (run?.ToolCallCheckpoint is not { CliApprovalId: { } approvalId } checkpoint
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        if (_cliApprovals is null)
        {
            throw new InvalidOperationException("The run waits on a CLI approval and no approval store is available.");
        }

        if (await _cliApprovals.DecideAsync(approvalId, tenantId, approve, decidedBy, cancellationToken) is not null)
        {
            return;
        }

        var record = await FindCliApprovalAsync(tenantId, run.UserId, approvalId, cancellationToken);
        if (record?.State == (approve ? CliApprovalState.Approved : CliApprovalState.Rejected))
        {
            return;
        }

        if (record?.State is CliApprovalState.Expired or CliApprovalState.Revoked)
        {
            await EndRunAfterCliApprovalLostAsync(run, record.State);
            throw new InvalidOperationException(record.State == CliApprovalState.Expired
                ? "The approval expired before it was decided, so the run was ended."
                : "The approval was revoked, so the run was ended.");
        }

        throw new InvalidOperationException(record is null
            ? "The approval could not be found."
            : "The approval is no longer pending.");
    }

    /// <summary>
    /// Reads one approval of the run's owner. <c>null</c> means it was not found, which is not the same as expired: callers never
    /// end a run on a miss.
    /// </summary>
    private async ValueTask<CliApprovalRecord?> FindCliApprovalAsync(string tenantId, string? userId, Guid approvalId, CancellationToken cancellationToken)
    {
        if (_cliApprovals is null)
        {
            return null;
        }

        var record = await _cliApprovals.GetAsync(approvalId, tenantId, cancellationToken);
        return record is not null && (string.IsNullOrEmpty(userId) || string.Equals(record.UserId, userId, StringComparison.Ordinal))
            ? record
            : null;
    }

    /// <summary>
    /// Ends a run whose CLI approval expired or was revoked while it waited: one <c>RunFailed</c> event, and the parent that
    /// waits on it is told.
    /// </summary>
    private async ValueTask<AgentRunEvent?> EndRunAfterCliApprovalLostAsync(AgentRun run, CliApprovalState state)
    {
        try
        {
            await _runStore.UpdateStateAsync(run.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: AgentRunState.WaitingForApproval);
        }
        catch (InvalidOperationException)
        {
            // Resumed, cancelled or ended by someone else first: nothing left to end here.
            return null;
        }

        var expired = state == CliApprovalState.Expired;
        var failed = await FinishAsync(
            run.Id, run.TenantId, AgentRunState.Failed, AgentRunEventType.RunFailed,
            expired ? "The approval expired before it was used, so the run was ended." : "The approval was revoked, so the run was ended.",
            expired ? "approval expired" : "approval revoked",
            data: new { reason = expired ? "approval_expired" : "approval_revoked" });
        if (run.ParentRunId is { } parentRunId)
        {
            await foreach (var _ in ResumeWaitingParentAsync(
                parentRunId, run.Id, AgentRunState.Failed, await ReadRunAnswerAsync(run.Id), run.TenantId, CancellationToken.None))
            {
            }
        }

        return failed;
    }

    /// <summary>
    /// Ends a paused run whose agent can no longer run it (removed, disabled or moved to another tenant): one <c>RunFailed</c> event with
    /// the reason, and the parent that waits on it is told. <c>null</c> when another caller resumed or ended the run first.
    /// </summary>
    private async ValueTask<AgentRunEvent?> EndRunWithUnavailableAgentAsync(AgentRun run, string reason)
    {
        try
        {
            await _runStore.UpdateStateAsync(run.Id, AgentRunState.Running, CancellationToken.None, expectedFrom: run.State);
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var failed = await FinishAsync(
            run.Id, run.TenantId, AgentRunState.Failed, AgentRunEventType.RunFailed,
            $"The run was ended because it could not continue: {reason}.",
            "agent unavailable",
            data: new { reason = "agent_unavailable" });
        if (run.ParentRunId is { } parentRunId)
        {
            await foreach (var _ in ResumeWaitingParentAsync(
                parentRunId, run.Id, AgentRunState.Failed, await ReadRunAnswerAsync(run.Id), run.TenantId, CancellationToken.None))
            {
            }
        }

        return failed;
    }

    private static void RequireDecider(string? decidedBy)
    {
        if (string.IsNullOrWhiteSpace(decidedBy))
        {
            throw new ArgumentException("The approver's identity is required.", nameof(decidedBy));
        }
    }

    /// <summary>
    /// Requires a named decider and enforces the requester-versus-approver rule for privileged tools: the
    /// user who started a run cannot approve that run's privileged tool calls. The rule is checked here, before
    /// the durable compare-and-set, so a refused decider never changes the run.
    /// </summary>
    private async Task EnsureApproverIsAllowedAsync(
        AgentRun? run,
        string toolCallId,
        string? decidedBy,
        CancellationToken cancellationToken)
    {
        RequireDecider(decidedBy);

        var checkpoint = run?.ToolCallCheckpoint;
        if (run is null
            || checkpoint?.WaitingForApprovalCallId is null
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        if (_toolApprovals.RefusesApprover(run.TenantId, run.UserId, decidedBy))
        {
            throw new InvalidOperationException($"Tool call '{toolCallId}' was not approved. {ToolApprovalOptions.SecondPersonRequired}");
        }

        var waitingToolName = checkpoint.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        // The live descriptor decides, resolved as the loop resolves it (registry first, case-insensitive,
        // and a tool from a registry or a skill is found even when the agent does not list it).
        var descriptor = agent is null || waitingToolName is null
            ? null
            : await ResolveToolDescriptorAsync(agent, waitingToolName, run.TenantId, cancellationToken);
        if (descriptor?.Risk == ToolRisk.Privileged
            && string.Equals(decidedBy, run.UserId, StringComparison.OrdinalIgnoreCase)
            && !SoleApproverGrant.Covers(run.Id, toolCallId, decidedBy))
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' is privileged and cannot be approved by the user who requested the run.");
        }

        // A destructive or privileged call whose arguments were cut for the approver cannot be approved: what runs includes a part
        // nobody saw (an injected model can put the payload after 16 KB of harmless text). It can be rejected, and the agent can ask again
        // with arguments that fit. A tool that hides its arguments shows nothing by design and is not judged by this.
        if (descriptor is { Risk: ToolRisk.Destructive or ToolRisk.Privileged, HideApprovalArguments: false }
            && checkpoint.CliApprovalId is null
            && checkpoint.Calls.FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal)) is { } pendingCall
            && ApprovalArguments.Redact(pendingCall.ArgumentsJson) is { Truncated: true } shown)
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' cannot be approved: its arguments were too large to show in full ({string.Join(", ", shown.TruncatedFields)}). Reject it so the agent can ask again with smaller arguments.");
        }
    }

    /// <summary>
    /// A decision can only name the call the run is paused on, and the run must still be resumable
    /// from this instance. A paused run with no durable history and no transcript in its checkpoint (one written by an earlier
    /// build) cannot be continued, so the decision is refused rather than recorded for a run that
    /// would then complete silently.
    /// </summary>
    private void EnsureDecisionCanBeTaken(AgentRun? run, string toolCallId)
    {
        if (run is { State: AgentRunState.WaitingForApproval, ToolCallCheckpoint: { WaitingForApprovalCallId: not null, ApprovalGranted: null, CliPauseCount: null, CreatedAt: { } pausedAt } }
            && _toolApprovals.Timeout > TimeSpan.Zero
            && pausedAt + _toolApprovals.Timeout <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' can no longer be decided: the approval expired. The run is ended.");
        }

        if (run is { State: AgentRunState.WaitingForApproval, ToolCallCheckpoint.WaitingForApprovalCallId: not null }
            && !HasResumableTranscript(run))
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' cannot be decided: the run has no saved session and no saved transcript.");
        }
    }

    /// <summary>
    /// Refuses the approval, before anything is recorded, when the person who asked can no longer run the tool (permission removed or
    /// user deactivated): the call would be denied on resume, after the approver was told it was approved.
    /// </summary>
    private async Task EnsureRequesterMayStillRunAsync(AgentRun? run, string toolCallId, CancellationToken cancellationToken)
    {
        var checkpoint = run?.ToolCallCheckpoint;
        if (run is null || string.IsNullOrWhiteSpace(run.UserId) || checkpoint?.CliApprovalId is not null
            || !string.Equals(checkpoint?.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        // Said before the tool is looked at: a deactivated account loses the tool for that reason, whatever the tool requires. A run
        // whose user the store does not know (accounts kept elsewhere) is left to the authorization below.
        if (_userAccess is not null
            && await _userAccess.GetByIdAsync(run.TenantId, run.UserId, cancellationToken) is { Profile.IsActive: false })
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' was not approved: the account of the person who asked is deactivated. Reject it to end the request.");
        }

        var toolName = checkpoint!.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        var descriptor = agent is null || toolName is null
            ? null
            : await ResolveToolDescriptorAsync(agent, toolName, run.TenantId, cancellationToken);
        if (descriptor is null)
        {
            return;
        }

        var context = new ToolInvocationContext(toolCallId, descriptor.Name, "{}", run.Id, run.TenantId) { UserId = run.UserId };
        if (!(await _authorizationService.AuthorizeToolAsync(descriptor, context, cancellationToken)).IsAllowed)
        {
            throw new InvalidOperationException(
                $"Tool call '{toolCallId}' was not approved: the person who asked can no longer run this tool. Reject it to end the request.");
        }
    }

    /// <summary>
    /// Refuses the approval, before anything is recorded, when the pending call's tool needs statements that are missing or
    /// invalid, when the terms changed since the run paused, or when statements are sent for a tool that declares none.
    /// </summary>
    private async Task EnsureApprovalValuesAsync(
        AgentRun? run, string toolCallId, IReadOnlyDictionary<string, string>? values,
        CancellationToken cancellationToken)
    {
        var checkpoint = run?.ToolCallCheckpoint;
        if (run is null || !string.Equals(checkpoint?.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal))
        {
            return;
        }

        var toolName = checkpoint!.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        var agent = await _agentRegistry.GetAsync(run.AgentId, run.TenantId, run.VersionId, cancellationToken);
        var requirement = agent is null || toolName is null
            ? null
            : (await ResolveToolDescriptorAsync(agent, toolName, run.TenantId, cancellationToken))?.ApprovalRequirement;

        if (requirement is null)
        {
            // Statements nobody asked for are refused; a call that paused with terms must not lose them unnoticed.
            if (values is { Count: > 0 } || checkpoint.ApprovalTermsHash is not null)
            {
                throw new ApprovalAttestationException(["This call has no such statements, or its terms are no longer available."]);
            }

            return;
        }

        var errors = requirement.Validate(values);
        if (errors.Count == 0 && !string.Equals(checkpoint.ApprovalTermsHash, requirement.TermsHash, StringComparison.Ordinal))
        {
            errors = ["The terms changed after the run paused. Reject this call and ask again."];
        }

        if (errors.Count > 0)
        {
            throw new ApprovalAttestationException(errors);
        }
    }

    /// <summary>
    /// Whether the run can be continued: either its durable session history is available, or its checkpoint
    /// holds the transcript the run paused with.
    /// </summary>
    private bool HasResumableTranscript(AgentRun run)
        => (_messageStore is not null && !string.IsNullOrEmpty(run.SessionId) && Guid.TryParse(run.SessionId, out _))
            || !string.IsNullOrEmpty(run.ToolCallCheckpoint?.TranscriptJson);

    private static readonly System.Text.Json.JsonSerializerOptions TranscriptJsonOptions = AIJsonUtilities.DefaultOptions;

    /// <summary>
    /// Serializes the transcript a run without durable history keeps while it waits. A transcript over
    /// <see cref="RuntimeLimits.MaxPausedTranscriptBytes"/> ends the run as failed (the returned event), never pauses it.
    /// Only sizes are logged, never content.
    /// </summary>
    private async ValueTask<(string? Json, AgentRunEvent? Failure)> CapturePausedTranscriptAsync(
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
        AgentRunId runId,
        string tenantId)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(WithoutImages(messages), TranscriptJsonOptions);
        var size = System.Text.Encoding.UTF8.GetByteCount(json);
        if (size <= _runtimeLimits.MaxPausedTranscriptBytes)
        {
            return (json, null);
        }

        _logger?.LogWarning(
            "Run {RunId} was not paused: its transcript is {Size} bytes and the limit is {Limit}.",
            runId.Value, size, _runtimeLimits.MaxPausedTranscriptBytes);
        var failure = await FinishAsync(
            runId,
            tenantId,
            AgentRunState.Failed,
            AgentRunEventType.RunFailed,
            "The run's transcript is too large to pause.",
            "The run's transcript is too large to pause.",
            data: new { reason = "paused_transcript_too_large", category = nameof(LariErrorCategory.InvalidRequest), size, limit = _runtimeLimits.MaxPausedTranscriptBytes });
        return (null, failure);
    }

    private static List<Microsoft.Extensions.AI.ChatMessage>? ReadPausedTranscript(string? json)
        => string.IsNullOrEmpty(json)
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<List<Microsoft.Extensions.AI.ChatMessage>>(json, TranscriptJsonOptions);
}
