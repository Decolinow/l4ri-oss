using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The screen of a tenant's backup approver: the privileged calls and background actions asked for by the only person who could approve them. It lists and
/// decides nothing for anyone else (an empty list, or 404). Approving takes a fresh authenticator code and a reason, typed by a
/// person signed in without a narrowed or personal access token, and is audited. CLI requests are not listed.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/approvals/backup")]
public sealed class BackupApprovalsController(
    IAgentRuntime runtime,
    IAgentRunOrchestrator orchestrator,
    IRunStore runStore,
    IRunEventBus runEventBus,
    ILogger<BackupApprovalsController> logger,
    ISecurityAuditStore? audit = null,
    IToolRegistry? toolRegistry = null,
    ApprovalDecisionNotifier? decisionNotifier = null,
    RunDrainTracker? drain = null,
    IEnumerable<IToolDecisionObserver>? observers = null,
    IUserAccessStore? users = null,
    IEnumerable<IApprovalPreviewSource>? previewSources = null,
    IBackgroundActionService? actions = null,
    ISecretEncryptionService? encryption = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null) : ControllerBase
{
    private const string Via = "backup approver, authenticator code";
    private const int MaxReasonLength = 500;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>The calls waiting for the caller as backup approver.</summary>
    [HttpGet]
    public async Task<IActionResult> Pending(CancellationToken cancellationToken)
    {
        var items = new List<object>();
        if (StepUpForCaller() is { } stepUp)
        {
            var eligible = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var runs = await runStore.ListByStateAsync(TenantId, AgentRunState.WaitingForApproval, null, 500, 0, cancellationToken);
            foreach (var run in runs.OrderBy(run => run.CreatedAt))
            {
                if (run.ToolCallCheckpoint is not { WaitingForApprovalCallId: { } callId, ApprovalGranted: null, CliApprovalId: null } checkpoint
                    || string.IsNullOrWhiteSpace(run.UserId)) continue;
                if (!eligible.TryGetValue(run.UserId, out var may))
                {
                    may = eligible[run.UserId] = await stepUp.IsBackupApproverForAsync(TenantId, UserId, run.UserId, cancellationToken);
                }

                if (!may || !await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(toolRegistry, run, callId, cancellationToken)) continue;
                var call = checkpoint.Calls.FirstOrDefault(c => string.Equals(c.CallId, callId, StringComparison.Ordinal));
                if (call is null || !await ApproverAccess.MayShowCallAsync(accessChecks, User, run, callId, cancellationToken)) continue;
                var descriptor = toolRegistry is null ? null : await toolRegistry.GetDescriptorAsync(call.ToolName, run.TenantId, cancellationToken);
                var shown = descriptor is null || descriptor.HideApprovalArguments ? null : ApprovalArguments.Redact(call.ArgumentsJson);
                var requester = users is null ? null : (await users.GetByIdAsync(TenantId, run.UserId, cancellationToken))?.Profile.DisplayName;
                items.Add(new
                {
                    runId = run.Id.Value,
                    toolCallId = callId,
                    toolName = call.ToolName,
                    requestedByName = requester,
                    requestedAt = checkpoint.CreatedAt ?? run.CreatedAt,
                    arguments = shown?.Value,
                    argumentsTruncated = shown?.Truncated ?? false,
                    argumentsTruncatedFields = shown?.TruncatedFields ?? [],
                    preview = shown is null
                        ? null
                        : await ApprovalPreviews.ReadAsync(previewSources, new ApprovalPreviewRequest(
                            new ToolInvocationContext(callId, call.ToolName, call.ArgumentsJson, run.Id, run.TenantId)
                            {
                                UserId = UserId,
                                BrandId = run.BrandId
                            }, run.UserId), cancellationToken)
                });
            }

            if (actions is not null) await AddBackgroundAsync(items, stepUp, eligible, cancellationToken);
        }

        return Ok(new { items });
    }

    private async Task AddBackgroundAsync(
        List<object> items, SoleApproverStepUp stepUp, Dictionary<string, bool> eligible, CancellationToken cancellationToken)
    {
        var pending = await actions!.ListAsync(
            new BackgroundActionQuery(TenantId) { Statuses = [BackgroundActionStatus.PendingApproval], Limit = BackgroundActionQuery.MaxLimit },
            cancellationToken);
        foreach (var action in pending.OrderBy(action => action.RequestedAt))
        {
            // The service reads an action past its expiry as expired.
            if (action.Status != BackgroundActionStatus.PendingApproval || action.TenantId != TenantId
                || string.IsNullOrWhiteSpace(action.UserId)) continue;
            if (!eligible.TryGetValue(action.UserId, out var may))
            {
                may = eligible[action.UserId] = await stepUp.IsBackupApproverForAsync(TenantId, UserId, action.UserId, cancellationToken);
            }

            if (!may) continue;
            var descriptor = toolRegistry is null ? null : await toolRegistry.GetDescriptorAsync(action.ToolName, TenantId, cancellationToken);
            if (!IsPrivileged(action, descriptor)) continue;
            var json = descriptor is null || descriptor.HideApprovalArguments ? null : BackgroundActionService.Unprotect(action, encryption);
            var shown = json is null ? null : ApprovalArguments.Redact(json);
            var run = await runStore.GetAsync(new AgentRunId(action.RunId), TenantId, cancellationToken);
            if (!await ApproverAccess.MayShowAsync(accessChecks, User, TenantId, new AgentRunId(action.RunId), run, action.ToolCallId,
                action.ToolName, BackgroundActionService.Unprotect(action, encryption), action.UserId, cancellationToken)) continue;
            var requester = users is null ? null : (await users.GetByIdAsync(TenantId, action.UserId, cancellationToken))?.Profile.DisplayName;
            items.Add(new
            {
                kind = "background",
                actionId = action.Id,
                runId = action.RunId,
                toolCallId = action.ToolCallId,
                toolName = action.ToolName,
                requestedByName = requester,
                requestedAt = action.RequestedAt,
                arguments = shown?.Value,
                argumentsTruncated = shown?.Truncated ?? false,
                argumentsTruncatedFields = shown?.TruncatedFields ?? [],
                preview = shown is null || run is null
                    ? null
                    : await ApprovalPreviews.ReadAsync(previewSources, new ApprovalPreviewRequest(
                        new ToolInvocationContext(action.ToolCallId, action.ToolName, json!, run.Id, TenantId)
                        {
                            UserId = UserId,
                            BrandId = run.BrandId
                        }, action.UserId), cancellationToken)
            });
        }
    }

    /// <summary>Approves one background action with the backup approver's code and reason.</summary>
    [HttpPost("background/{actionId}/approve")]
    public async Task<IActionResult> ApproveBackground(string actionId, [FromBody] BackupApprovalRequest request, CancellationToken cancellationToken)
    {
        var reason = request?.Reason?.Trim();
        if (reason is not { Length: >= 3 and <= MaxReasonLength }) return BadRequest(new { message = "Say why you are approving this request." });
        if (await FindBackgroundAsync(actionId, cancellationToken) is not { } found) return NotFound();
        if (await runStore.GetAsync(new AgentRunId(found.Action.RunId), TenantId, cancellationToken) is { } origin
            && await ApproverAccess.IsTargetMissingAsync(previewSources, User, origin.Id, origin,
                new ToolCallCheckpointEntry(found.Action.Id, found.Action.ToolName,
                    BackgroundActionService.Unprotect(found.Action, encryption) ?? "{}"), cancellationToken))
        {
            return TargetMissing();
        }

        // Before the code is checked, so a refusal does not spend it.
        if (!await MayApproveBackgroundAsync(found.Action, cancellationToken)) return NoAccess();

        var (check, result) = await found.StepUp.ApproveBackgroundAsBackupAsync(
            actions!, found.Action, UserId, request!.Code ?? string.Empty, reason, cancellationToken);
        return check switch
        {
            SoleApproverCheck.Accepted => Recorded(result!),
            SoleApproverCheck.WrongCode => BadRequest(new { message = "The code is not right. Type the current one from your authenticator app." }),
            SoleApproverCheck.Locked => Conflict(new { message = "Too many wrong codes. Wait 15 minutes and try again." }),
            _ => NotFound()
        };
    }

    /// <summary>Denies one background action; refusing needs a reason and no code.</summary>
    [HttpPost("background/{actionId}/reject")]
    public async Task<IActionResult> RejectBackground(string actionId, [FromBody] BackupRejectionRequest? request, CancellationToken cancellationToken)
    {
        var reason = request?.Reason?.Trim();
        if (reason is { Length: > MaxReasonLength }) return BadRequest(new { message = $"The reason must be at most {MaxReasonLength} characters." });
        if (await FindBackgroundAsync(actionId, cancellationToken) is not { } found
            || !await MayApproveBackgroundAsync(found.Action, cancellationToken)) return NotFound();
        if (string.IsNullOrEmpty(reason)) return BadRequest(new { message = "A reason is required to deny a background action." });
        var result = await found.StepUp.RejectBackgroundAsBackupAsync(actions!, found.Action, UserId, reason, cancellationToken);
        return result is null ? NotFound() : Recorded(result);
    }

    private IActionResult TargetMissing()
        => Conflict(new { code = ApproverAccess.TargetMissingCode, message = ApproverAccess.TargetMissingMessage });

    private IActionResult NoAccess() => StatusCode(StatusCodes.Status403Forbidden, new { message = ApprovalAccess.Refused });

    private async ValueTask<bool> MayApproveBackgroundAsync(BackgroundAction action, CancellationToken cancellationToken)
        => accessChecks?.Any() != true
            || await ApprovalAccess.MayApproveAsync(accessChecks,
                await runStore.GetAsync(new AgentRunId(action.RunId), TenantId, cancellationToken) is { } run
                    ? BackgroundActionService.AccessRequest(action, run, UserId, encryption, null)
                    : null, cancellationToken);

    private IActionResult Recorded(BackgroundActionDecisionResult result)
        => result.Outcome switch
        {
            BackgroundActionDecisionOutcome.Ok => Ok(new { message = "Decision recorded." }),
            BackgroundActionDecisionOutcome.NotFound => NotFound(),
            _ => Conflict(new { message = result.Message })
        };

    private async ValueTask<(SoleApproverStepUp StepUp, BackgroundAction Action)?> FindBackgroundAsync(string actionId, CancellationToken cancellationToken)
    {
        if (actions is null
            || StepUpForCaller() is not { } stepUp
            || await actions.GetAsync(TenantId, actionId, cancellationToken) is not { Status: BackgroundActionStatus.PendingApproval } action
            || !string.Equals(action.TenantId, TenantId, StringComparison.Ordinal)
            || !await stepUp.IsBackupApproverForAsync(TenantId, UserId, action.UserId, cancellationToken))
        {
            return null;
        }

        var descriptor = toolRegistry is null ? null : await toolRegistry.GetDescriptorAsync(action.ToolName, TenantId, cancellationToken);
        return IsPrivileged(action, descriptor) ? (stepUp, action) : null;
    }

    // Stricter of the recorded and the live risk; a tool the registry no longer resolves counts as privileged.
    private bool IsPrivileged(BackgroundAction action, ToolDescriptor? descriptor)
        => action.Risk == ToolRisk.Privileged
            || (toolRegistry is not null && (descriptor is null || descriptor.Risk == ToolRisk.Privileged));

    /// <summary>Approves one call with the backup approver's code and reason.</summary>
    [HttpPost("{runId:guid}/{toolCallId}/approve")]
    public async Task<IActionResult> Approve(Guid runId, string toolCallId, [FromBody] BackupApprovalRequest request, CancellationToken cancellationToken)
    {
        var reason = request?.Reason?.Trim();
        if (reason is not { Length: >= 3 and <= MaxReasonLength }) return BadRequest(new { message = "Say why you are approving this request." });
        if (await FindAsync(runId, toolCallId, cancellationToken) is not { } found) return NotFound();
        var (stepUp, run) = found;
        // Before the code is checked, so a refusal does not spend it.
        if (run.ToolCallCheckpoint?.Calls.FirstOrDefault(c => c.CallId == toolCallId) is { } call
            && await ApproverAccess.IsTargetMissingAsync(previewSources, User, run.Id, run, call, cancellationToken))
        {
            return TargetMissing();
        }

        if (!await ApprovalAccess.MayApproveAsync(accessChecks, run, toolCallId, UserId, null, cancellationToken)) return NoAccess();

        return await stepUp.VerifyBackupAsync(TenantId, UserId, run.UserId, request!.Code ?? string.Empty, toolCallId, cancellationToken) switch
        {
            SoleApproverCheck.Accepted => await DecideAsync(run, toolCallId, approve: true, reason, cancellationToken),
            SoleApproverCheck.WrongCode => BadRequest(new { message = "The code is not right. Type the current one from your authenticator app." }),
            SoleApproverCheck.Locked => Conflict(new { message = "Too many wrong codes. Wait 15 minutes and try again." }),
            _ => NotFound()
        };
    }

    /// <summary>Rejects one call; refusing needs no code.</summary>
    [HttpPost("{runId:guid}/{toolCallId}/reject")]
    public async Task<IActionResult> Reject(Guid runId, string toolCallId, [FromQuery] string? reason, CancellationToken cancellationToken)
    {
        if (reason is { Length: > MaxReasonLength }) return BadRequest(new { message = $"The reason must be at most {MaxReasonLength} characters." });
        if (await FindAsync(runId, toolCallId, cancellationToken) is not { } found
            || !await ApprovalAccess.MayApproveAsync(accessChecks, found.Run, toolCallId, UserId, null, cancellationToken)) return NotFound();
        return await DecideAsync(found.Run, toolCallId, approve: false, reason, cancellationToken);
    }

    private SoleApproverStepUp? StepUpForCaller()
        => !User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken)
            && PermissionCeilings.FromPrincipal(User) is null
            && !string.IsNullOrWhiteSpace(UserId)
                ? SoleApproverStepUp.TryCreate(HttpContext.RequestServices)
                : null;

    private async ValueTask<(SoleApproverStepUp StepUp, AgentRun Run)?> FindAsync(Guid runId, string toolCallId, CancellationToken cancellationToken)
    {
        if (StepUpForCaller() is not { } stepUp
            || await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken) is not { } run
            || !string.Equals(run.TenantId, TenantId, StringComparison.Ordinal)
            || run.State != AgentRunState.WaitingForApproval
            || run.ToolCallCheckpoint is not { ApprovalGranted: null, CliApprovalId: null } checkpoint
            || !string.Equals(checkpoint.WaitingForApprovalCallId, toolCallId, StringComparison.Ordinal)
            || !await stepUp.IsBackupApproverForAsync(TenantId, UserId, run.UserId, cancellationToken)
            || !await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(toolRegistry, run, toolCallId, cancellationToken))
        {
            return null;
        }

        return (stepUp, run);
    }

    private async ValueTask<IActionResult> DecideAsync(AgentRun run, string toolCallId, bool approve, string? reason, CancellationToken cancellationToken)
    {
        var service = new ToolDecisionService(runtime, runStore, new Resumer((id, tenant) => _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
            orchestrator, runStore, runEventBus, logger, id, tenant, drain))), toolRegistry, audit, decisionNotifier, observers,
            accessChecks: accessChecks);
        var result = await service.DecideAsync(new ToolDecision(run, toolCallId, TenantId, UserId, approve)
        {
            Reason = reason,
            AuditReason = true,
            Via = Via,
            MayApprovePrivileged = true
        }, cancellationToken);
        return result.Status == ToolDecisionStatus.Ok ? Ok(new { message = "Decision recorded." }) : Conflict(new { message = result.Message });
    }

    private sealed class Resumer(Action<AgentRunId, string> resume) : IDecidedRunResumer
    {
        public void Resume(AgentRunId runId, string tenantId) => resume(runId, tenantId);
    }
}

/// <summary>The body of a backup approval.</summary>
/// <param name="Code">The backup approver's current authenticator code.</param>
/// <param name="Reason">Why they approve.</param>
public sealed record BackupApprovalRequest(string? Code, string? Reason);

/// <summary>The body of a backup denial of a background action.</summary>
/// <param name="Reason">Why it is denied.</param>
public sealed record BackupRejectionRequest(string? Reason);
