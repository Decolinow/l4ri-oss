using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.Logging;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// The one path of a tool approval decision: delegated target, privileged rule, audit facts, token ceiling, runtime, audit,
/// run event and resume. The console controller, the hub and the channel reply all go through it.
/// </summary>
public sealed class ToolDecisionService(
    IAgentRuntime runtime,
    IRunStore runStore,
    IDecidedRunResumer resumer,
    IToolRegistry? toolRegistry = null,
    ISecurityAuditStore? audit = null,
    ApprovalDecisionNotifier? decisionNotifier = null,
    IEnumerable<IToolDecisionObserver>? observers = null,
    ILogger<ToolDecisionService>? logger = null,
    SoleApproverStepUp? soleApprover = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null) : IToolDecisionService
{
    /// <summary>
    /// True when the call the run is paused on is privileged. A tool whose descriptor does not resolve counts as privileged; a
    /// call the run is not paused on and a CLI operation do not.
    /// </summary>
    public static async ValueTask<bool> IsPrivilegedCallAsync(
        IToolRegistry? toolRegistry, AgentRun run, string toolCallId, CancellationToken cancellationToken)
    {
        var toolName = run.ToolCallCheckpoint?.Calls
            .FirstOrDefault(call => string.Equals(call.CallId, toolCallId, StringComparison.Ordinal))?.ToolName;
        if (toolName is null || run.ToolCallCheckpoint?.CliPauseCount is not null)
        {
            return false;
        }

        if (toolRegistry is null)
        {
            return true;
        }

        var descriptor = await toolRegistry.GetDescriptorAsync(toolName, run.TenantId, cancellationToken);
        return descriptor is null || descriptor.Risk == ToolRisk.Privileged;
    }

    /// <inheritdoc />
    public async ValueTask<ToolDecisionResult> DecideAsync(ToolDecision decision, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var tenantId = decision.TenantId;
        var toolCallId = decision.ToolCallId;
        if (decision.Approve && decision.InputOrigin.IsVoice())
        {
            return new ToolDecisionResult(ToolDecisionStatus.Forbidden, "An approval by audio does not count.");
        }

        // The approval of a delegated specialist waits on the child run; deciding by the root run reaches it.
        var runId = decision.Run.Id;
        AgentRun? target = decision.Run;
        if (decision.Run.ToolCallCheckpoint?.WaitingForDelegation is not null)
        {
            runId = await DelegatedApproval.ResolveAsync(runStore, decision.Run.Id, tenantId, toolCallId, cancellationToken);
            if (runId != decision.Run.Id)
            {
                target = await runStore.GetAsync(runId, tenantId, cancellationToken);
            }
        }

        // Approving a privileged call is a separate privilege; rejecting never needs it.
        if (decision.Approve
            && !decision.MayApprovePrivileged
            && target is not null
            && await IsPrivilegedCallAsync(toolRegistry, target, toolCallId, cancellationToken))
        {
            return new ToolDecisionResult(ToolDecisionStatus.Forbidden, "Approving a privileged tool call requires the privileged tools permission.");
        }

        // The approver must reach what the action belongs to, the requester included.
        if (decision.Approve
            && !await ApprovalAccess.MayApproveAsync(
                accessChecks, target, toolCallId, decision.DecidedBy, decision.PermissionCeiling, cancellationToken))
        {
            return new ToolDecisionResult(ToolDecisionStatus.Forbidden, ApprovalAccess.Refused);
        }

        // Read before the decision, so the audit entry does not depend on the checkpoint that the resume clears.
        var (toolName, risk) = await ToolDecisionAudit.DescribeCallAsync(toolRegistry, target, toolCallId, cancellationToken);

        if (!await DecisionCeiling.TryApplyAsync(runStore, runId, tenantId, decision.PermissionCeiling, cancellationToken))
        {
            return new ToolDecisionResult(ToolDecisionStatus.Conflict, DecisionCeiling.Refused);
        }

        // Last before the decision, so a code is only spent on a call that can take it.
        IDisposable? grant = null;
        if (decision.Approve && decision.SoleApproverCode is { } code)
        {
            if (await CheckSoleApproverAsync(decision, target, toolCallId, code, cancellationToken) is { } refusal)
            {
                return refusal;
            }

            grant = SoleApproverGrant.For(runId, toolCallId, decision.DecidedBy!);
        }

        try
        {
            using var pass = grant;
            if (!decision.Approve)
            {
                await runtime.RejectToolAsync(runId, tenantId, toolCallId, decision.Reason, decidedBy: decision.DecidedBy, cancellationToken: cancellationToken);
            }
            else if (decision.Values is { Count: > 0 } values)
            {
                await runtime.ApproveToolAsync(runId, tenantId, toolCallId, decision.DecidedBy, values, cancellationToken);
            }
            else
            {
                await runtime.ApproveToolAsync(runId, tenantId, toolCallId, decision.DecidedBy, cancellationToken);
            }
        }
        catch (ApprovalAttestationException exception)
        {
            return new ToolDecisionResult(ToolDecisionStatus.AttestationRequired, exception.Message, exception);
        }
        catch (ArgumentException exception)
        {
            return new ToolDecisionResult(ToolDecisionStatus.Invalid, exception.Message, exception);
        }
        catch (InvalidOperationException exception)
        {
            return new ToolDecisionResult(ToolDecisionStatus.Conflict, exception.Message, exception);
        }

        await ToolDecisionAudit.RecordAsync(
            audit,
            decision.Approve ? SecurityAuditAction.ToolApprovalGranted : SecurityAuditAction.ToolApprovalRejected,
            tenantId,
            decision.DecidedBy,
            runId.Value,
            toolCallId,
            cancellationToken,
            decision.Approve && grant is null && !decision.AuditReason ? null : decision.Reason,
            toolName,
            risk,
            grant is null ? decision.Via : "own request, sole approver, authenticator code");

        if (decisionNotifier is not null && target is not null)
        {
            // Not the caller's token: a caller that goes away once the decision is recorded must not cancel the rest.
            await decisionNotifier.PublishAsync(
                target, toolCallId, decision.Approve, decision.DecidedBy, decision.Approve ? null : decision.Reason, CancellationToken.None);
        }

        foreach (var observer in observers ?? [])
        {
            try
            {
                await observer.OnDecidedAsync(tenantId, runId, toolCallId, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // The decision is recorded: a failed observer must not stop the resume.
                logger?.LogWarning(exception, "A decision observer failed for run {RunId}.", runId.Value);
            }
        }

        resumer.Resume(runId, tenantId);
        return new ToolDecisionResult(ToolDecisionStatus.Ok);
    }

    private async ValueTask<ToolDecisionResult?> CheckSoleApproverAsync(
        ToolDecision decision, AgentRun? target, string toolCallId, string code, CancellationToken cancellationToken)
    {
        var allowed = soleApprover is not null
            && target is not null
            && !string.IsNullOrWhiteSpace(decision.DecidedBy)
            && string.Equals(decision.DecidedBy, target.UserId, StringComparison.OrdinalIgnoreCase)
            && decision.MayApprovePrivileged
            && decision.PermissionCeiling is null
            && decision.Via is null
            && decision.InputOrigin == InputOrigin.Typed
            && await IsPrivilegedCallAsync(toolRegistry, target, toolCallId, cancellationToken);
        if (!allowed)
        {
            return new ToolDecisionResult(ToolDecisionStatus.Forbidden, "You cannot approve your own request.");
        }

        if (string.IsNullOrWhiteSpace(decision.Reason) || decision.Reason.Trim().Length < 3)
        {
            return new ToolDecisionResult(ToolDecisionStatus.Invalid, "Say why you are approving your own request.");
        }

        return await soleApprover!.VerifyAsync(decision.TenantId, decision.DecidedBy!, code, toolCallId, cancellationToken) switch
        {
            SoleApproverCheck.Accepted => null,
            SoleApproverCheck.WrongCode => new ToolDecisionResult(ToolDecisionStatus.Invalid, "The code is not right. Type the current one from your authenticator app."),
            SoleApproverCheck.Locked => new ToolDecisionResult(ToolDecisionStatus.Conflict, "Too many wrong codes. Wait 15 minutes and try again."),
            _ => new ToolDecisionResult(ToolDecisionStatus.Forbidden, "You cannot approve your own request.")
        };
    }
}
