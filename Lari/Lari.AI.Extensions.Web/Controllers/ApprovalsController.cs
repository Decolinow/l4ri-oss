using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Run-level decisions on the tool calls a run is paused on (<c>WaitingForApproval</c>): approve, reject, or resume. Any authenticated user of
/// the tenant (<c>[Authorize]</c> plus the tenant claim) may call it, but only on a run they can reach: the run must belong to the caller's
/// tenant and be owned by the caller, or the caller must hold <c>lari.runs.manage_all</c>. A run that does not exist, belongs to another tenant, or
/// is out of the caller's scope answers 404, so existence is not revealed; a run without an owner is reachable only with <c>lari.runs.manage_all</c>.
/// A decision is audited with the deciding user, published as an <c>ApprovalDecided</c> run event, and the run is resumed in the background.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/runs/{runId}/approvals")]
public class ApprovalsController : ControllerBase
{
    private readonly IAgentRuntime _runtime;
    private readonly IAgentRunOrchestrator _orchestrator;
    private readonly IRunStore _runStore;
    private readonly IRunEventBus _runEventBus;
    private readonly ILogger<ApprovalsController> _logger;
    private readonly ISecurityAuditStore? _audit;
    private readonly IToolRegistry? _toolRegistry;
    private readonly ApprovalDecisionNotifier? _decisionNotifier;

    /// <summary>Creates the controller; the audit store, tool registry and decision notifier are optional and the matching step is skipped when absent.</summary>
    /// <param name="runtime">Records the approval or rejection on the run's checkpoint.</param>
    /// <param name="orchestrator">Resumes the run after a decision.</param>
    /// <param name="runStore">Loads the run for the access check and the paused-state check.</param>
    /// <param name="runEventBus">Live event bus the background resume publishes to.</param>
    /// <param name="logger">Logger used by the background resume.</param>
    /// <param name="audit">Optional security audit store for the decision entries.</param>
    /// <param name="toolRegistry">Optional registry used to decide whether the paused call is privileged.</param>
    /// <param name="decisionNotifier">Optional publisher of the <c>ApprovalDecided</c> run event.</param>
    public ApprovalsController(
        IAgentRuntime runtime,
        IAgentRunOrchestrator orchestrator,
        IRunStore runStore,
        IRunEventBus runEventBus,
        ILogger<ApprovalsController> logger,
        ISecurityAuditStore? audit = null,
        IToolRegistry? toolRegistry = null,
        ApprovalDecisionNotifier? decisionNotifier = null)
    {
        _runtime = runtime;
        _orchestrator = orchestrator;
        _runStore = runStore;
        _runEventBus = runEventBus;
        _logger = logger;
        _audit = audit;
        _toolRegistry = toolRegistry;
        _decisionNotifier = decisionNotifier;
    }

    /// <summary>
    /// <c>POST api/lari/runs/{runId}/approvals/{toolCallId}/approve</c>. Approves the tool call the run is paused on and starts the run
    /// continuation in the background; no body. Approving a call of a privileged tool (an unresolvable tool counts as privileged) also needs
    /// <c>lari.tools.privileged</c>. Returns 200 with a <c>message</c>; 400 for a blank tool call id or when the runtime rejects the id
    /// (<see cref="ArgumentException"/>); 403 when a privileged call is approved without the permission; 404 when the run is not reachable by the
    /// caller; 409 when the runtime refuses the decision (for example the run is not waiting on that call).
    /// </summary>
    /// <param name="runId">The run the call belongs to.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{toolCallId}/approve")]
    public async Task<IActionResult> Approve(Guid runId, string toolCallId)
    {
        if (!await CanAccessRunAsync(runId)) return NotFound();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return BadRequest(new { message = "A tool call id is required." });
        }

        // Approving a privileged call is a separate privilege from being able to see the run.
        if (!PrivilegedApprovalPolicy.MayApprovePrivileged(User)
            && await IsPrivilegedCallAsync(runId, toolCallId))
        {
            return Forbid();
        }

        // Read before the decision, so the audit entry does not depend on the checkpoint that the resume clears.
        var facts = await DescribeCallAsync(runId, toolCallId);

        try
        {
            await _runtime.ApproveToolAsync(
                new AgentRunId(runId),
                CurrentTenantId(),
                toolCallId,
                decidedBy: CurrentUserId(),
                cancellationToken: HttpContext.RequestAborted);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }

        await RecordDecisionAsync(SecurityAuditAction.ToolApprovalGranted, runId, toolCallId, facts: facts);
        await PublishDecisionAsync(runId, toolCallId, approved: true, reason: null);

        // The decision endpoint is complete from the caller's perspective:
        // resume is dispatched for both approve and reject, so API clients do
        // not need a second request to unblock the run.
        StartResume(runId, CurrentTenantId());
        return Ok(new { message = "Tool call approved; run continuation started." });
    }

    /// <summary>
    /// <c>POST api/lari/runs/{runId}/approvals/{toolCallId}/reject?reason=...</c>. Rejects the pending tool call (the agent is told the call was
    /// rejected) and starts the run continuation in the background; no body, and no privileged-tool permission is needed to reject. Returns 200 with a
    /// <c>message</c>; 400 when the reason is longer than 500 characters (checked before the run lookup), the tool call id is blank, or the runtime
    /// rejects the id; 404 when the run is not reachable by the caller; 409 when the runtime refuses the decision.
    /// </summary>
    /// <param name="runId">The run the call belongs to.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="reason">Optional reason (at most 500 characters), recorded in the audit entry and the run event.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{toolCallId}/reject")]
    public async Task<IActionResult> Reject(Guid runId, string toolCallId, [FromQuery] string? reason)
    {
        if (reason is not null
            && reason.Length > Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength)
        {
            return BadRequest(new { message = $"The reason must be at most {Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength} characters." });
        }

        if (!await CanAccessRunAsync(runId)) return NotFound();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return BadRequest(new { message = "A tool call id is required." });
        }

        var facts = await DescribeCallAsync(runId, toolCallId);

        try
        {
            await _runtime.RejectToolAsync(
                new AgentRunId(runId),
                CurrentTenantId(),
                toolCallId,
                reason,
                decidedBy: CurrentUserId(),
                cancellationToken: HttpContext.RequestAborted);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }

        await RecordDecisionAsync(SecurityAuditAction.ToolApprovalRejected, runId, toolCallId, reason, facts);
        await PublishDecisionAsync(runId, toolCallId, approved: false, reason);
        StartResume(runId, CurrentTenantId());
        return Ok(new { message = "Tool call rejected; run continuation started." });
    }

    /// <summary>
    /// <c>POST api/lari/runs/{runId}/approvals/resume</c>. Starts the continuation of a run that is already waiting for approval; no body.
    /// Returns 200 with a <c>message</c>; 404 when the run is not reachable by the caller; 409 when the run is not in <c>WaitingForApproval</c>.
    /// </summary>
    /// <param name="runId">The run to resume.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("resume")]
    public async Task<IActionResult> Resume(Guid runId)
    {
        if (!await CanAccessRunAsync(runId)) return NotFound();

        // Checked before the background resume starts, so a run that is not paused is reported to the
        // caller instead of failing unobserved in the background task.
        var run = await _runStore.GetAsync(new AgentRunId(runId), CurrentTenantId(), HttpContext.RequestAborted);
        if (run?.State != AgentRunState.WaitingForApproval)
        {
            return Conflict(new { message = "Run is not waiting for approval." });
        }

        StartResume(runId, CurrentTenantId());
        return Ok(new { message = "Resume process started." });
    }

    /// <summary>
    /// Publishes the ApprovalDecided run event, so subscribers on every replica see the decision; a failure never fails the decision, and a
    /// caller that goes away once the decision is recorded does not cancel the publish (or the resume that follows it).
    /// </summary>
    private async Task PublishDecisionAsync(Guid runId, string toolCallId, bool approved, string? reason)
    {
        if (_decisionNotifier is null)
        {
            return;
        }

        var run = await _runStore.GetAsync(new AgentRunId(runId), CurrentTenantId(), CancellationToken.None);
        if (run is not null)
        {
            await _decisionNotifier.PublishAsync(run, toolCallId, approved, CurrentUserId(), reason, CancellationToken.None);
        }
    }

    private async ValueTask<bool> IsPrivilegedCallAsync(Guid runId, string toolCallId)
    {
        var run = await _runStore.GetAsync(new AgentRunId(runId), CurrentTenantId(), HttpContext.RequestAborted);
        return run is not null
            && await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(
                _toolRegistry, run, toolCallId, HttpContext.RequestAborted);
    }

    private string? CurrentUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private string CurrentTenantId() => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    /// <summary>Records who approved or rejected a tool call of a run, so the decision is traceable.</summary>
    private Task RecordDecisionAsync(
        SecurityAuditAction action, Guid runId, string toolCallId, string? reason = null, ToolApprovalAudit.CallFacts? facts = null)
        => ToolApprovalAudit.RecordAsync(
            _audit,
            action,
            User.FindFirstValue(LariClaimTypes.TenantId),
            CurrentUserId(),
            runId,
            toolCallId,
            HttpContext.RequestAborted,
            reason,
            facts?.ToolName,
            facts?.Risk);

    /// <summary>The tool and risk of the call the run is paused on (nothing when the run is gone or paused on another call).</summary>
    private async ValueTask<ToolApprovalAudit.CallFacts> DescribeCallAsync(Guid runId, string toolCallId)
    {
        var run = await _runStore.GetAsync(new AgentRunId(runId), CurrentTenantId(), HttpContext.RequestAborted);
        return await ToolApprovalAudit.DescribeCallAsync(_toolRegistry, run, toolCallId, HttpContext.RequestAborted);
    }

    // The tenant is passed in, read from the request while it is alive: the task may start after the request is gone.
    private void StartResume(Guid runId, string tenantId)
    {
        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
            _orchestrator, _runStore, _runEventBus, _logger, new AgentRunId(runId), tenantId));
    }

    private async ValueTask<bool> CanAccessRunAsync(Guid runId)
    {
        var run = await _runStore.GetAsync(
            new AgentRunId(runId),
            CurrentTenantId(),
            HttpContext.RequestAborted);
        if (run is null
            || !string.Equals(
                run.TenantId,
                User.FindFirstValue(LariClaimTypes.TenantId),
                StringComparison.Ordinal))
        {
            return false;
        }

        // A run with no owner (run.UserId empty) is not "anyone's to
        // approve" — that would let any authenticated tenant member approve
        // a Privileged tool call that should require explicit Administrator
        // escalation. Only a holder of lari.runs.manage_all, or the run's own
        // owner, may act on it.
        return LariAuthorization.Has(User, LariPermissions.RunsManageAll)
            || (!string.IsNullOrWhiteSpace(run.UserId)
                && string.Equals(
                    run.UserId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    StringComparison.Ordinal));
    }
}
