using Lari.AI.Api.Security;
using Lari.AI.Extensions.Web;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.BackgroundActions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Background actions in the approvals family: the durable tool calls an agent started without waiting for them (see
/// <c>docs/runtime/background-tools.md</c>). They are listed next to the inline approvals of <see cref="ApprovalsInboxController"/> and decided
/// here, but approving one does not resume any run: it only clears the action for the background executor. Access follows the inline
/// approvals: an administrator sees every action of the tenant, any other user the actions they requested; an action outside that
/// scope answers 404, like an id that does not exist. A privileged tool needs the privileged-approval permission to approve, as inline.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[Route("api/lari/approvals/background")]
public sealed class BackgroundApprovalsController(
    IBackgroundActionService actions,
    IToolRegistry? toolRegistry = null) : ControllerBase
{
    private const int MaxPageSize = 100;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private bool SeesAllRuns => LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    /// <summary>
    /// The actions of the caller's scope, newest first. <c>view=pending</c> lists those waiting for a decision, <c>view=history</c> the rest;
    /// <c>status</c> (a name, or several separated by commas) overrides the view. Filters: <c>tool</c> (contains), <c>agentId</c>.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] string? view,
        [FromQuery] string? status,
        [FromQuery] string? tool,
        [FromQuery] Guid? agentId,
        [FromQuery] int limit = 25,
        [FromQuery] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxPageSize) return BadRequest(new { message = $"limit must be between 1 and {MaxPageSize}." });
        if (offset < 0) return BadRequest(new { message = "offset cannot be negative." });
        if (string.IsNullOrWhiteSpace(UserId) && !SeesAllRuns) return Forbid();

        IReadOnlyList<BackgroundActionStatus>? statuses = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = new List<BackgroundActionStatus>();
            foreach (var part in status.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Enum.TryParse<BackgroundActionStatus>(part, ignoreCase: true, out var one) || !Enum.IsDefined(one))
                {
                    return BadRequest(new { message = $"Unknown status '{part}'. Use: {string.Join(", ", Enum.GetNames<BackgroundActionStatus>())}." });
                }

                parsed.Add(one);
            }

            statuses = parsed;
        }
        else if (string.Equals(view, "pending", StringComparison.OrdinalIgnoreCase))
        {
            statuses = [BackgroundActionStatus.PendingApproval];
        }
        else if (string.Equals(view, "history", StringComparison.OrdinalIgnoreCase))
        {
            statuses = Enum.GetValues<BackgroundActionStatus>().Where(s => s != BackgroundActionStatus.PendingApproval).ToArray();
        }
        else if (!string.IsNullOrWhiteSpace(view))
        {
            return BadRequest(new { message = "view must be 'pending' or 'history'." });
        }

        var query = new BackgroundActionQuery(TenantId)
        {
            UserId = SeesAllRuns ? null : UserId,
            AgentId = agentId,
            ToolName = null,
            Statuses = statuses,
            Offset = offset,
            // One more than asked tells whether another page exists.
            Limit = limit + 1
        };
        // The tool filter is a substring match, so it is applied here on the page the store returns.
        var page = string.IsNullOrWhiteSpace(tool)
            ? await actions.ListAsync(query, cancellationToken)
            : (await actions.ListAsync(query with { Offset = 0, Limit = BackgroundActionQuery.MaxLimit }, cancellationToken))
                .Where(a => a.ToolName.Contains(tool.Trim(), StringComparison.OrdinalIgnoreCase))
                .Skip(offset)
                .Take(limit + 1)
                .ToList();
        var mayApprovePrivileged = PrivilegedApprovalPolicy.MayApprovePrivileged(User);
        var items = new List<BackgroundActionDto>();
        foreach (var action in page.Take(limit))
        {
            items.Add(await ToDtoAsync(action, mayApprovePrivileged, cancellationToken));
        }

        return Ok(new { items, hasMore = page.Count > limit, limit, offset });
    }

    /// <summary>One action with its timeline, result and error.</summary>
    [HttpGet("{actionId}")]
    public async Task<IActionResult> Get(string actionId, CancellationToken cancellationToken)
    {
        var action = await FindAsync(actionId, cancellationToken);
        if (action is null) return NotFound();
        var dto = await ToDtoAsync(action, PrivilegedApprovalPolicy.MayApprovePrivileged(User), cancellationToken);
        return Ok(new { action = dto, timeline = Timeline(action) });
    }

    /// <summary>Clears a pending action for the executor. It does not resume the agent run.</summary>
    [HttpPost("{actionId}/approve")]
    public async Task<IActionResult> Approve(string actionId, CancellationToken cancellationToken)
    {
        var action = await FindAsync(actionId, cancellationToken);
        if (action is null) return NotFound();

        // Approving a privileged tool is a separate privilege from being able to see the action.
        if (!PrivilegedApprovalPolicy.MayApprovePrivileged(User) && await IsPrivilegedAsync(action, cancellationToken))
        {
            return Forbid();
        }

        // The live descriptor may be privileged even when the stored risk was not: the requester still cannot approve it.
        if (string.Equals(UserId, action.UserId, StringComparison.OrdinalIgnoreCase) && await IsPrivilegedAsync(action, cancellationToken))
        {
            return Conflict(new { message = BackgroundActionService.RequesterMayNotApprovePrivileged, status = action.Status.ToString() });
        }

        var result = await actions.ApproveAsync(TenantId, action.Id, UserId, cancellationToken);
        return Respond(result, "Background action approved; it will run in the background.");
    }

    /// <summary>Denies a pending action; the tool never runs. A reason is required.</summary>
    [HttpPost("{actionId}/deny")]
    public async Task<IActionResult> Deny(string actionId, [FromBody] BackgroundActionDecisionRequest? request, CancellationToken cancellationToken)
    {
        // The reason is checked before the lookup: its length says nothing about whether the action exists.
        var reason = request?.Reason;
        if (ReasonTooLong(reason) is { } tooLong) return tooLong;
        var action = await FindAsync(actionId, cancellationToken);
        if (action is null) return NotFound();
        if (string.IsNullOrWhiteSpace(reason)) return BadRequest(new { message = "A reason is required to deny a background action." });

        var result = await actions.RejectAsync(TenantId, action.Id, UserId, reason, cancellationToken);
        return Respond(result, "Background action denied; the tool did not run.");
    }

    /// <summary>Withdraws a pending action, or an approved one that has not started.</summary>
    [HttpPost("{actionId}/cancel")]
    public async Task<IActionResult> Cancel(string actionId, [FromBody] BackgroundActionDecisionRequest? request, CancellationToken cancellationToken)
    {
        if (ReasonTooLong(request?.Reason) is { } tooLong) return tooLong;
        var action = await FindAsync(actionId, cancellationToken);
        if (action is null) return NotFound();

        var result = await actions.CancelAsync(TenantId, action.Id, UserId, request?.Reason, cancellationToken);
        return Respond(result, "Background action cancelled; the tool did not run.");
    }

    private IActionResult? ReasonTooLong(string? reason)
        => reason is not null && reason.Length > Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength
            ? BadRequest(new { message = $"The reason must be at most {Lari.AI.Runtime.BackgroundActions.BackgroundActionService.MaxDecisionReasonLength} characters." })
            : null;

    private IActionResult Respond(BackgroundActionDecisionResult result, string message)
        => result.Outcome switch
        {
            BackgroundActionDecisionOutcome.Ok => Ok(new { message, action = ToSummary(result.Action!) }),
            BackgroundActionDecisionOutcome.NotFound => NotFound(),
            _ => Conflict(new { message = result.Message, status = result.Action?.Status.ToString() })
        };

    // Same scope as the inline approvals: an administrator reaches every action of the tenant, any other user their own. The store
    // already hides another tenant's action; a refused scope answers like a missing id so existence is not revealed.
    private async Task<BackgroundAction?> FindAsync(string actionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(UserId) && !SeesAllRuns) return null;
        var action = await actions.GetAsync(TenantId, actionId, cancellationToken);
        if (action is null || !string.Equals(action.TenantId, TenantId, StringComparison.Ordinal)) return null;
        return SeesAllRuns || string.Equals(action.UserId, UserId, StringComparison.Ordinal) ? action : null;
    }

    // The live descriptor decides; a tool that no longer resolves counts as privileged, like an inline call.
    private async ValueTask<bool> IsPrivilegedAsync(BackgroundAction action, CancellationToken cancellationToken)
    {
        if (action.Risk == ToolRisk.Privileged) return true;
        if (toolRegistry is null) return false;
        var descriptor = await toolRegistry.GetDescriptorAsync(action.ToolName, action.TenantId, cancellationToken);
        return descriptor is null || descriptor.Risk == ToolRisk.Privileged;
    }

    private async ValueTask<BackgroundActionDto> ToDtoAsync(BackgroundAction action, bool mayApprovePrivileged, CancellationToken cancellationToken)
    {
        var privileged = await IsPrivilegedAsync(action, cancellationToken);
        var pending = action.Status == BackgroundActionStatus.PendingApproval;
        return new BackgroundActionDto(
            action.Id,
            "background",
            action.Status.ToString(),
            action.ToolName,
            action.Risk.ToString(),
            action.Annotation,
            action.ArgumentsSummary,
            action.AgentId,
            action.AgentName,
            action.RunId,
            action.RootRunId,
            string.IsNullOrWhiteSpace(action.SessionId) ? null : action.SessionId,
            action.UserId,
            action.RequestedAt,
            action.ExpiresAt,
            action.RequiresApproval,
            action.DecidedBy,
            action.DecidedAt,
            action.DecisionReason,
            action.StartedAt,
            action.FinishedAt,
            action.Attempts,
            action.Result,
            action.ResultTruncated,
            action.ResultReference,
            action.Error,
            action.ErrorCode,
            privileged,
            pending && (!privileged || (mayApprovePrivileged && !string.Equals(UserId, action.UserId, StringComparison.OrdinalIgnoreCase))),
            action.Status is BackgroundActionStatus.PendingApproval or BackgroundActionStatus.Approved);
    }

    private static object ToSummary(BackgroundAction action) => new { id = action.Id, status = action.Status.ToString() };

    private static IReadOnlyList<TimelineEntry> Timeline(BackgroundAction action)
    {
        var entries = new List<TimelineEntry>
        {
            new("requested", action.RequestedAt, action.RequiresApproval ? "Requested by the agent; waiting for approval." : "Requested by the agent; no approval needed.", action.UserId)
        };
        if (action.DecidedAt is { } decidedAt)
        {
            var verb = action.Status switch
            {
                BackgroundActionStatus.Rejected => "denied",
                BackgroundActionStatus.Cancelled => "cancelled",
                _ => action.RequiresApproval ? "approved" : "cleared"
            };
            entries.Add(new(verb, decidedAt, action.DecisionReason, action.DecidedBy));
        }

        if (action.StartedAt is { } startedAt)
        {
            entries.Add(new("started", startedAt, action.Attempts > 1 ? $"Attempt {action.Attempts}." : null, null));
        }

        if (action.FinishedAt is { } finishedAt && action.Status is BackgroundActionStatus.Succeeded or BackgroundActionStatus.Failed or BackgroundActionStatus.Expired)
        {
            entries.Add(new(action.Status.ToString().ToLowerInvariant(), finishedAt, action.Status == BackgroundActionStatus.Failed ? action.Error : null, null));
        }

        return entries.OrderBy(e => e.At).ToList();
    }

    /// <summary>Optional body of the deny and cancel calls.</summary>
    /// <param name="Reason">Why the action is denied or cancelled; at most 500 characters. Required for deny, optional for cancel.</param>
    public sealed record BackgroundActionDecisionRequest(string? Reason);

    /// <summary>One step in the timeline of a background action.</summary>
    /// <param name="Event">The step: <c>requested</c>, <c>approved</c>, <c>denied</c>, <c>cancelled</c>, <c>cleared</c> (no approval was needed), <c>started</c>, or the final status in lower case (<c>succeeded</c>, <c>failed</c>, <c>expired</c>).</param>
    /// <param name="At">When the step happened.</param>
    /// <param name="Detail">Free text for the step (the decision reason, the attempt number, or the error of a failed action), or null.</param>
    /// <param name="By">The user behind the step, when there is one.</param>
    public sealed record TimelineEntry(string Event, DateTimeOffset At, string? Detail, string? By);

    /// <summary>The view of a background action returned by the list and get calls.</summary>
    /// <param name="Id">The action id.</param>
    /// <param name="Kind">Always <c>background</c>, to tell these items from inline approvals in the shared inbox.</param>
    /// <param name="Status">The <c>BackgroundActionStatus</c> name.</param>
    /// <param name="ToolName">The tool the agent started.</param>
    /// <param name="Risk">The risk recorded when the action was requested.</param>
    /// <param name="Annotation">The tool's annotation, when it has one.</param>
    /// <param name="ArgumentsSummary">A short summary of the arguments, as stored with the action.</param>
    /// <param name="AgentId">The agent that requested the action.</param>
    /// <param name="AgentName">The agent's name, when known.</param>
    /// <param name="RunId">The run that requested the action.</param>
    /// <param name="RootRunId">The root run when the requesting run is a delegated one.</param>
    /// <param name="SessionId">The chat session, or null when blank.</param>
    /// <param name="RequestedBy">The user id the action was requested for.</param>
    /// <param name="RequestedAt">When the action was requested.</param>
    /// <param name="ExpiresAt">When a pending action stops being approvable.</param>
    /// <param name="RequiresApproval">Whether a human decision was needed before the tool could run.</param>
    /// <param name="DecidedBy">Who approved, denied or cancelled it.</param>
    /// <param name="DecidedAt">When the decision was taken.</param>
    /// <param name="DecisionReason">The reason given with the decision.</param>
    /// <param name="StartedAt">When the executor started the tool.</param>
    /// <param name="FinishedAt">When the tool finished.</param>
    /// <param name="Attempts">How many times the executor attempted the tool.</param>
    /// <param name="Result">The stored result text, when the tool produced one.</param>
    /// <param name="ResultTruncated">Whether <paramref name="Result"/> was cut.</param>
    /// <param name="ResultReference">A reference to the full result when it is stored elsewhere.</param>
    /// <param name="Error">The failure message of a failed action.</param>
    /// <param name="ErrorCode">The machine code of the failure.</param>
    /// <param name="RequiresPrivilege">Whether the tool is privileged now (the live descriptor decides; an unresolvable tool counts as privileged).</param>
    /// <param name="CanApprove">Whether the caller may approve it now: it is pending and, for a privileged tool, the caller holds <c>lari.tools.privileged</c> and is not the requester.</param>
    /// <param name="CanCancel">Whether it can still be cancelled (pending or approved).</param>
    public sealed record BackgroundActionDto(
        string Id,
        string Kind,
        string Status,
        string ToolName,
        string Risk,
        string? Annotation,
        string ArgumentsSummary,
        Guid AgentId,
        string? AgentName,
        Guid RunId,
        Guid? RootRunId,
        string? SessionId,
        string RequestedBy,
        DateTimeOffset RequestedAt,
        DateTimeOffset ExpiresAt,
        bool RequiresApproval,
        string? DecidedBy,
        DateTimeOffset? DecidedAt,
        string? DecisionReason,
        DateTimeOffset? StartedAt,
        DateTimeOffset? FinishedAt,
        int Attempts,
        string? Result,
        bool ResultTruncated,
        string? ResultReference,
        string? Error,
        string? ErrorCode,
        bool RequiresPrivilege,
        bool CanApprove,
        bool CanCancel);
}
