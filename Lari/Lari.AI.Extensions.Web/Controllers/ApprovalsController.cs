using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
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
/// is out of the caller's scope (another person's run whose brand or company the caller does not reach included) answers 404, so existence is not revealed; a run without an owner is reachable only with <c>lari.runs.manage_all</c>.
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
    private readonly RunDrainTracker? _drain;
    private readonly IEnumerable<IToolDecisionObserver>? _observers;
    private readonly IUserAccessStore? _users;
    private readonly IEnumerable<IApprovalPreviewSource>? _previewSources;

    private readonly IEnumerable<IApprovalAccessCheck>? _accessChecks;
    private readonly IAgentRunEventStore? _eventStore;
    private readonly IPermissionCatalog? _permissionCatalog;

    /// <summary>Creates the controller; the audit store, tool registry and decision notifier are optional and the matching step is skipped when absent.</summary>
    /// <param name="runtime">Records the approval or rejection on the run's checkpoint.</param>
    /// <param name="orchestrator">Resumes the run after a decision.</param>
    /// <param name="runStore">Loads the run for the access check and the paused-state check.</param>
    /// <param name="runEventBus">Live event bus the background resume publishes to.</param>
    /// <param name="logger">Logger used by the background resume.</param>
    /// <param name="audit">Optional security audit store for the decision entries.</param>
    /// <param name="toolRegistry">Optional registry used to decide whether the paused call is privileged.</param>
    /// <param name="decisionNotifier">Optional publisher of the <c>ApprovalDecided</c> run event.</param>
    /// <param name="drain">Optional tracker that makes a stopping host wait for the resumed run.</param>
    /// <param name="observers">Told after a decision, for example to close a channel approval prompt.</param>
    /// <param name="users">Optional user store, used to name who decided a call that someone else already decided.</param>
    /// <param name="previewSources">Optional module previews; a decision is refused when the target of the call no longer exists.</param>
    /// <param name="accessChecks">Optional host rules that decide whether the approver reaches what the action belongs to.</param>
    /// <param name="eventStore">The run history the host rules read the tool calls from; without it a restricted caller reaches less.</param>
    /// <param name="permissionCatalog">Tells the grant-restricted permissions; without it the Administrator role alone approves nothing of a module.</param>
    public ApprovalsController(
        IAgentRuntime runtime,
        IAgentRunOrchestrator orchestrator,
        IRunStore runStore,
        IRunEventBus runEventBus,
        ILogger<ApprovalsController> logger,
        ISecurityAuditStore? audit = null,
        IToolRegistry? toolRegistry = null,
        ApprovalDecisionNotifier? decisionNotifier = null,
        RunDrainTracker? drain = null,
        IEnumerable<IToolDecisionObserver>? observers = null,
        IUserAccessStore? users = null,
        IEnumerable<IApprovalPreviewSource>? previewSources = null,
        IEnumerable<IApprovalAccessCheck>? accessChecks = null,
        IAgentRunEventStore? eventStore = null,
        IPermissionCatalog? permissionCatalog = null)
    {
        _permissionCatalog = permissionCatalog;
        _accessChecks = accessChecks;
        _eventStore = eventStore;
        _previewSources = previewSources;
        _users = users;
        _observers = observers;
        _drain = drain;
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
    /// continuation in the background. The body is optional and carries the statements a tool's approval requirement asks for; when
    /// they are missing or invalid the answer is 400 with <c>code</c> <c>approval_attestation_required</c> and an <c>errors</c> list. Approving a call of a privileged tool (an unresolvable tool counts as privileged) also needs
    /// <c>lari.tools.privileged</c>. Returns 200 with a <c>message</c>; 400 for a blank tool call id or when the runtime rejects the id
    /// (<see cref="ArgumentException"/>); 403 when a privileged call is approved without the permission; 404 when the run is not reachable by the
    /// caller; 409 when the runtime refuses the decision (for example the run is not waiting on that call).
    /// </summary>
    /// <param name="runId">The run the call belongs to.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="decision">Optional statements made with the approval.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{toolCallId}/approve")]
    public async Task<IActionResult> Approve(
        Guid runId, string toolCallId,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ApprovalDecisionRequest? decision = null)
    {
        if (decision?.Reason is { } why && why.Length > Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength)
        {
            return BadRequest(new { message = $"The reason must be at most {Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength} characters." });
        }

        if (await ReadAccessibleRunAsync(runId) is not { } accessible) return NotFound();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return BadRequest(new { message = "A tool call id is required." });
        }

        if (await RefusedApprovalAsync(accessible, toolCallId) is { } refused) return refused;

        var result = await DecideAsync(new ToolDecision(accessible, toolCallId, CurrentTenantId(), CurrentUserId(), Approve: true)
        {
            Values = decision?.Values,
            // A token is not a person at the screen, so it never carries a code.
            SoleApproverCode = User.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken) ? null : decision?.Code,
            Reason = decision?.Reason,
            MayApprovePrivileged = PrivilegedApprovalPolicy.MayApprovePrivileged(User),
            PermissionCeiling = PermissionCeilings.FromPrincipal(User)
        });

        // The decision endpoint is complete from the caller's perspective: resume is dispatched for both approve and
        // reject, so API clients do not need a second request to unblock the run.
        // A refused code names why: a bare 403 reads as a missing permission.
        if (result.Status == ToolDecisionStatus.Forbidden && (decision?.Code is not null || result.Message == ApprovalAccess.Refused))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = result.Message });
        }

        return await AlreadyDecidedAsync(runId, toolCallId, result)
            ?? ToActionResult(result, "Tool call approved; run continuation started.");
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

        if (await ReadAccessibleRunAsync(runId) is not { } accessible) return NotFound();
        if (string.IsNullOrWhiteSpace(toolCallId))
        {
            return BadRequest(new { message = "A tool call id is required." });
        }

        var result = await DecideAsync(new ToolDecision(accessible, toolCallId, CurrentTenantId(), CurrentUserId(), Approve: false)
        {
            Reason = reason,
            PermissionCeiling = PermissionCeilings.FromPrincipal(User)
        });
        return await AlreadyDecidedAsync(runId, toolCallId, result)
            ?? ToActionResult(result, "Tool call rejected; run continuation started.");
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
        if (await ReadAccessibleRunAsync(runId) is not { } run) return NotFound();

        // Checked before the background resume starts, so a run that is not paused is reported to the
        // caller instead of failing unobserved in the background task.
        if (run.State != AgentRunState.WaitingForApproval)
        {
            return Conflict(new { message = "Run is not waiting for approval." });
        }

        // A root run that waits on a delegated child is resumed through that child, whose completion continues the root.
        var target = await DelegatedApproval.ResolveAsync(_runStore, new AgentRunId(runId), CurrentTenantId(), null, HttpContext.RequestAborted);
        if (!await TryLimitToCallerAsync(target.Value)) return Conflict(new { message = DecisionCeiling.Refused });
        StartResume(target.Value, CurrentTenantId());
        return Ok(new { message = "Resume process started." });
    }

    private async ValueTask<IActionResult?> RefusedApprovalAsync(AgentRun accessible, string toolCallId)
        => await ApproverAccess.RefusalAsync(
            _runStore, _toolRegistry, _previewSources, User, accessible, CurrentTenantId(), toolCallId, HttpContext.RequestAborted, _permissionCatalog) switch
        {
            ApprovalRefusal.NoModuleAccess
                => StatusCode(StatusCodes.Status403Forbidden, new { message = ApproverAccess.NoModuleAccessMessage }),
            ApprovalRefusal.TargetMissing
                => Conflict(new { code = ApproverAccess.TargetMissingCode, message = ApproverAccess.TargetMissingMessage }),
            _ => null
        };

    private ValueTask<ToolDecisionResult> DecideAsync(ToolDecision decision)
        => new ToolDecisionService(
                _runtime, _runStore, new RequestResumer(this), _toolRegistry, _audit, _decisionNotifier, _observers,
                soleApprover: decision.SoleApproverCode is null ? null : SoleApproverStepUp.TryCreate(HttpContext.RequestServices),
                accessChecks: _accessChecks)
            .DecideAsync(decision, HttpContext.RequestAborted);

    private IActionResult ToActionResult(ToolDecisionResult result, string message) => result.Status switch
    {
        ToolDecisionStatus.Ok => Ok(new { message }),
        ToolDecisionStatus.Forbidden => Forbid(),
        ToolDecisionStatus.Invalid => BadRequest(new { message = result.Message }),
        ToolDecisionStatus.AttestationRequired when result.Error is ApprovalAttestationException attestation
            => BadRequest(new { code = ApprovalAttestationException.Code, message = attestation.Message, errors = attestation.Errors }),
        _ => Conflict(new { message = result.Message })
    };

    /// <summary>
    /// A second decision on a call: the 409 says it was already decided and by whom. Null when the refusal has another cause or no
    /// earlier decision of this run and call is on record; only a caller who may reach the run gets here.
    /// </summary>
    private async ValueTask<IActionResult?> AlreadyDecidedAsync(Guid runId, string toolCallId, ToolDecisionResult result)
    {
        if (result.Status != ToolDecisionStatus.Conflict || _audit is null || _users is null) return null;
        var tenantId = CurrentTenantId();
        var entries = await _audit.ListAsync(tenantId, null, 500, HttpContext.RequestAborted);
        var earlier = entries.FirstOrDefault(entry =>
            entry.Action is SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected
            && string.Equals(entry.Identifier, toolCallId, StringComparison.Ordinal)
            && ToolApprovalAudit.TryParseDetail(entry.Detail, out var decidedRun, out _)
            && decidedRun == runId);
        if (earlier is null || string.IsNullOrWhiteSpace(earlier.UserId)) return null;
        var profile = (await _users.GetByIdAsync(tenantId, earlier.UserId, HttpContext.RequestAborted))?.Profile;
        var name = string.IsNullOrWhiteSpace(profile?.DisplayName) ? profile?.Email : profile.DisplayName;
        return string.IsNullOrWhiteSpace(name)
            ? null
            : Conflict(new { code = "approval_already_decided", message = $"This action was already decided by {name}.", decidedByName = name });
    }

    private sealed class RequestResumer(ApprovalsController controller) : IDecidedRunResumer
    {
        public void Resume(AgentRunId runId, string tenantId) => controller.StartResume(runId.Value, tenantId);
    }

    /// <summary>Keeps the run within a narrowed access token before the token lets it go on (<see cref="DecisionCeiling"/>).</summary>
    private ValueTask<bool> TryLimitToCallerAsync(Guid runId)
        => DecisionCeiling.TryApplyAsync(
            _runStore, new AgentRunId(runId), CurrentTenantId(), PermissionCeilings.FromPrincipal(User), HttpContext.RequestAborted);

    private string? CurrentUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private string CurrentTenantId() => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";

    // The tenant is passed in, read from the request while it is alive: the task may start after the request is gone.
    private void StartResume(Guid runId, string tenantId)
    {
        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
            _orchestrator, _runStore, _runEventBus, _logger, new AgentRunId(runId), tenantId, _drain));
    }

    /// <summary>The run when the caller may act on it, otherwise null.</summary>
    private async ValueTask<AgentRun?> ReadAccessibleRunAsync(Guid runId)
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
            return null;
        }

        // A run with no owner (run.UserId empty) is not "anyone's to
        // approve" — that would let any authenticated tenant member approve
        // a Privileged tool call that should require explicit Administrator
        // escalation. Only a holder of lari.runs.manage_all, or the run's own
        // owner, may act on it.
        var allowed = LariAuthorization.Has(User, LariPermissions.RunsManageAll)
            || (!string.IsNullOrWhiteSpace(run.UserId)
                && string.Equals(
                    run.UserId,
                    User.FindFirstValue(ClaimTypes.NameIdentifier),
                    StringComparison.Ordinal));
        // Acting on another person's run needs at least the reach that reading it needs: what cannot be read cannot be decided.
        return allowed && await ApproverAccess.MayShowRunAsync(_accessChecks, User, run, _eventStore, HttpContext.RequestAborted)
            ? run
            : null;
    }
}

/// <summary>The optional body of an approval.</summary>
/// <param name="Values">The statements, keyed by field name; a checkbox is <c>"true"</c> or <c>"false"</c>.</param>
public sealed record ApprovalDecisionRequest(Dictionary<string, string>? Values)
{
    /// <summary>Authenticator code of a requester who is the only one able to approve.</summary>
    public string? Code { get; init; }
    /// <summary>Why they approve their own request; required with <see cref="Code"/>.</summary>
    public string? Reason { get; init; }
}
