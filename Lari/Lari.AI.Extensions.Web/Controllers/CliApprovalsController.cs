using Lari.AI.Core.Agents.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Decisions on operations a CLI agent asked to run (typed workspace writes and commands). A decision is single-use: the
/// agent's identical request after an approval consumes it once. Members decide on their own requests; administrators on any
/// request in the tenant. When the run that asked is waiting in <c>WaitingForApproval</c>, a decision here is a decision on that
/// run and resumes it (the response says <c>resumed: true</c>); otherwise the response carries the legacy <c>resume</c> request.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/cli-approvals")]
public sealed class CliApprovalsController(
    ICliApprovalStore? approvals = null,
    ISecurityAuditStore? audit = null,
    IAgentRuntime? runtime = null,
    IAgentRunOrchestrator? orchestrator = null,
    IRunStore? runStore = null,
    IRunEventBus? runEventBus = null,
    ILogger<CliApprovalsController>? logger = null,
    ApprovalDecisionNotifier? decisionNotifier = null,
    RunDrainTracker? drain = null,
    ToolApprovalOptions? approvalOptions = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null) : ControllerBase
{
    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool SeesAllRuns => LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    /// <summary>
    /// <c>GET api/lari/cli-approvals</c>. Lists the CLI approval requests the caller may decide: all of the tenant for a holder of
    /// <c>lari.runs.manage_all</c>, otherwise only the caller's own. Each item has id, operation, summary, state (lower case), userId,
    /// createdAt, expiresAt, decidedBy and the chat sessionId when the request belongs to a Lari session. Returns 200, or 404 when no CLI approval
    /// store is configured.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        if (approvals is null) return NotFound();
        var records = await approvals.ListAsync(TenantId, SeesAllRuns ? null : UserId, cancellationToken);
        if (accessChecks?.Any() == true)
        {
            var shown = new List<CliApprovalRecord>();
            foreach (var record in records)
            {
                if (await MayReachAsync(record, PermissionCeilings.FromPrincipal(User), cancellationToken)) shown.Add(record);
            }

            records = shown;
        }

        return Ok(records.Select(r => new
        {
            r.Id, r.Operation, r.Summary, state = r.State.ToString().ToLowerInvariant(), r.UserId, r.CreatedAt, r.ExpiresAt, r.DecidedBy,
            sessionId = SessionIdOf(r)
        }));
    }

    /// <summary>
    /// <c>POST api/lari/cli-approvals/{id}/approve</c>. Approves a pending request; no body. Returns 200 with <c>id</c> and <c>state</c>, plus
    /// <c>resumed: true</c> when the run that asked was waiting on it (it is resumed in the background) or otherwise a <c>resume</c> object
    /// (sessionId and input) for the client to continue the conversation. 400 when the runtime rejects the decision as invalid; 404 when the request
    /// is not in the caller's scope or no store is configured; 409 when the runtime refuses the decision or the request is no longer pending.
    /// </summary>
    /// <param name="id">The approval request id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, CancellationToken cancellationToken) => Decide(id, approve: true, cancellationToken);

    /// <summary>
    /// <c>POST api/lari/cli-approvals/{id}/reject</c>. Rejects a pending request; no body. The response and the 400, 404 and 409 cases are those of
    /// <see cref="Approve"/>, except that no <c>resume</c> request is offered.
    /// </summary>
    /// <param name="id">The approval request id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{id:guid}/reject")]
    public Task<IActionResult> Reject(Guid id, CancellationToken cancellationToken) => Decide(id, approve: false, cancellationToken);

    /// <summary>
    /// <c>POST api/lari/cli-approvals/{id}/revoke</c>. Withdraws a request that is pending or approved but not yet consumed; no body. Returns 200
    /// with <c>id</c> and <c>state: "revoked"</c> and audits it as a rejection; 404 when the request is not in the caller's scope or no store
    /// is configured; 409 when there is nothing to revoke.
    /// </summary>
    /// <param name="id">The approval request id.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The HTTP result described above.</returns>
    [HttpPost("{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        if (approvals is null || !await CanDecideAsync(id, cancellationToken)) return NotFound();
        var record = await approvals.RevokeAsync(id, TenantId, UserId, cancellationToken);
        if (record is null) return Conflict(new { message = "Nothing to revoke: the request is not pending or approved." });
        await RecordAsync(SecurityAuditAction.ToolApprovalRejected, id, cancellationToken);
        return Ok(new { id, state = "revoked" });
    }

    private async Task<IActionResult> Decide(Guid id, bool approve, CancellationToken cancellationToken)
    {
        if (approvals is null || !await CanDecideAsync(id, cancellationToken)) return NotFound();

        if (approve && approvalOptions?.RequiresSecondPerson(TenantId) == true
            && await FindVisibleAsync(id, cancellationToken) is { } asked
            && approvalOptions.RefusesApprover(TenantId, asked.UserId, UserId))
        {
            return Conflict(new { message = ToolApprovalOptions.SecondPersonRequired });
        }

        var ceiling = PermissionCeilings.FromPrincipal(User);

        if (approve && accessChecks?.Any() == true && !await MayApproveAsync(id, ceiling, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ApprovalAccess.Refused });
        }

        // The run that asked is waiting for this decision: decide it as a decision on the run (the runtime records it on the
        // approval and on the run's checkpoint) and continue the run, like the run-level approval endpoints do.
        if (await FindWaitingRunAsync(id, cancellationToken) is { } waiting && runtime is not null && orchestrator is not null)
        {
            if (!await DecisionCeiling.TryApplyAsync(runStore!, waiting, TenantId, ceiling, cancellationToken))
                return Conflict(new { message = DecisionCeiling.Refused });

            try
            {
                if (approve)
                    await runtime.ApproveToolAsync(waiting, TenantId, id.ToString("D"), decidedBy: UserId, cancellationToken: cancellationToken);
                else
                    await runtime.RejectToolAsync(waiting, TenantId, id.ToString("D"), decidedBy: UserId, cancellationToken: cancellationToken);
            }
            catch (ArgumentException exception)
            {
                return BadRequest(new { message = exception.Message });
            }
            catch (InvalidOperationException exception)
            {
                return Conflict(new { message = exception.Message });
            }

            await RecordAsync(approve ? SecurityAuditAction.ToolApprovalGranted : SecurityAuditAction.ToolApprovalRejected, id, cancellationToken);
            // Not cancelled by a caller that goes away: the decision is recorded, so the run must be told about it and resumed.
            if (decisionNotifier is not null && await runStore!.GetAsync(waiting, TenantId, CancellationToken.None) is { } decidedRun)
            {
                await decisionNotifier.PublishAsync(decidedRun, id.ToString("D"), approve, UserId, reason: null, CancellationToken.None);
            }

            var tenantId = TenantId;
            _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
                orchestrator, runStore!, runEventBus!, (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, waiting, tenantId, drain));
            return Ok(new { id, state = approve ? "approved" : "rejected", resumed = true });
        }

        // No run waits, so a later run consumes the approval with its own permissions: a limited token cannot grant it.
        if (approve && ceiling is not null)
            return Conflict(new { message = "A limited access token can approve only a request that a run is waiting on." });

        var record = await approvals.DecideAsync(id, TenantId, approve, UserId, cancellationToken);
        if (record is null) return Conflict(new { message = "The request is no longer pending." });
        await RecordAsync(approve ? SecurityAuditAction.ToolApprovalGranted : SecurityAuditAction.ToolApprovalRejected, id, cancellationToken);
        // No run waits for this approval, so an approval hands the client the request that continues the conversation: POST it
        // to /api/lari/runs with the agent that is in use (the approval itself is consumed by the identical operation that
        // the continued run performs).
        var sessionId = approve ? SessionIdOf(record) : null;
        return Ok(new
        {
            id,
            state = record.State.ToString().ToLowerInvariant(),
            resume = sessionId is null ? null : new { sessionId, input = ResumeInput(record) }
        });
    }

    /// <summary>The Lari chat session a request belongs to, when its key is one.</summary>
    private static Guid? SessionIdOf(CliApprovalRecord record) => Guid.TryParse(record.SessionKey, out var id) ? id : null;

    internal static string ResumeInput(CliApprovalRecord record) => CliApprovalResumeText.Approved(record.Summary);

    /// <summary>The run that waits in <c>WaitingForApproval</c> on this very approval, or <c>null</c> when none does.</summary>
    private async Task<AgentRunId?> FindWaitingRunAsync(Guid approvalId, CancellationToken cancellationToken)
    {
        if (runStore is null) return null;
        if ((await FindVisibleAsync(approvalId, cancellationToken))?.RunId is not { } runId) return null;
        var run = await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken);
        return run is { State: AgentRunState.WaitingForApproval, ToolCallCheckpoint.CliApprovalId: { } waitingOn } && waitingOn == approvalId
            ? run.Id
            : null;
    }

    private async Task<bool> MayApproveAsync(Guid id, IReadOnlyList<string>? ceiling, CancellationToken cancellationToken)
        => await FindVisibleAsync(id, cancellationToken) is { } record && await MayReachAsync(record, ceiling, cancellationToken);

    // A request of no run has no pinned scope; one of a run that cannot be read is refused.
    private async Task<bool> MayReachAsync(CliApprovalRecord record, IReadOnlyList<string>? ceiling, CancellationToken cancellationToken)
    {
        AgentRun? run = null;
        if (record.RunId is { } runId)
        {
            run = runStore is null ? null : await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken);
            if (run is null) return false;
        }

        return await ApprovalAccess.MayApproveAsync(accessChecks, new ApprovalPreviewRequest(
            new ToolInvocationContext(record.Id.ToString("D"), string.Empty, "{}", run?.Id ?? new AgentRunId(Guid.Empty), TenantId)
            {
                UserId = UserId,
                BrandId = run?.BrandId,
                PermissionCeiling = ceiling
            }, record.UserId), cancellationToken);
    }

    // Another person's request is decided, rejected or revoked only by who reaches what its run belongs to.
    private async Task<bool> CanDecideAsync(Guid id, CancellationToken cancellationToken)
        => await FindVisibleAsync(id, cancellationToken) is { } record
            && (accessChecks?.Any() != true
                || string.Equals(record.UserId, UserId, StringComparison.Ordinal)
                || await MayReachAsync(record, PermissionCeilings.FromPrincipal(User), cancellationToken));

    /// <summary>The request with this id when the caller may see it: its own, or any of the tenant for who sees all runs.</summary>
    private async Task<CliApprovalRecord?> FindVisibleAsync(Guid id, CancellationToken cancellationToken)
    {
        var record = await approvals!.GetAsync(id, TenantId, cancellationToken);
        return record is not null && (SeesAllRuns || string.Equals(record.UserId, UserId, StringComparison.Ordinal)) ? record : null;
    }

    private Task RecordAsync(SecurityAuditAction action, Guid id, CancellationToken cancellationToken) =>
        ToolApprovalAudit.RecordAsync(audit, action, User.FindFirstValue(LariClaimTypes.TenantId), UserId, id, "cli-approval", cancellationToken);
}
