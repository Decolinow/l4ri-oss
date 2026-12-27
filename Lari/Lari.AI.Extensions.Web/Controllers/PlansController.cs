using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Work plans: see them, create one, approve it and control it while it runs. A caller sees their own plans; those of other users of
/// the tenant need <c>lari.runs.read_all</c> or <c>lari.runs.manage_all</c>, and changing them needs <c>lari.runs.manage_all</c>. A plan
/// the caller may not see, of this or of another tenant, answers 404. A change is a compare-and-set on the version: 409 carries the
/// current one. A caller a host limits to a part of the company (<see cref="ICompanyViewRestriction"/>) is shown their own plans only,
/// and those that name them to check a task. 422 carries the problems per task. Without a plan store every route answers 501.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.PlansRead)]
[RequireTenantClaim]
[Route("api/lari/plans")]
public sealed class PlansController(
    IAgentRegistry agentRegistry,
    ILogger<PlansController> logger,
    IWorkPlanStore? store = null,
    IPlanSettingsStore? settingsStore = null,
    IPlanPlanner? planner = null,
    IPlanUpdateNotifier? notifier = null,
    IToolRegistry? toolRegistry = null,
    PlanOptions? options = null,
    IRunStore? runStore = null,
    IRunCancellationStore? cancellations = null,
    IAgentRuntime? runtime = null,
    TimeProvider? clock = null,
    IAgentRunEventStore? eventStore = null,
    ISkillCatalog? skillCatalog = null,
    IEnumerable<IAdvisorModelRules>? advisorRules = null,
    IEnumerable<ICompanyViewRestriction>? restrictions = null,
    IEnumerable<IApprovalAccessCheck>? accessChecks = null) : ControllerBase
{
    // The plan tools change the plan only, never anything outside it.
    private static readonly HashSet<string> PlanToolNames = new(StringComparer.OrdinalIgnoreCase)
        { "plan_start", "plan_list_agents", "plan_create", "plan_update", "plan_read", "task_report", "task_note" };
    // As the planner's rule: writing the caller's own memories is not a write of the plan.
    private static readonly HashSet<string> OwnMemoryToolNames = new(StringComparer.OrdinalIgnoreCase) { "save_memory", "update_memory" };
    private const int MaxGoalLength = 8000;
    private const int MaxTitleLength = 200;
    private const int MaxReasonLength = 500;
    private const int MaxOperations = 100;
    private const int WriteRetries = 3;
    private const int MaxScopedScan = 5_000;

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId)!;
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private PlanOptions Options => options ?? new PlanOptions();

    // What a change writes besides the plan itself.
    private sealed record Change(WorkPlan Plan, PlanEventKind Kind, string Summary, string? TaskId = null)
    {
        public IReadOnlyList<string> ChangedTaskIds { get; init; } = TaskId is null ? [] : [TaskId];
        public IReadOnlyList<Guid> RunsToStop { get; init; } = [];
    }

    /// <summary>The caller's plans, newest first. <c>owner</c>: a user id or <c>all</c>, for who may see other users' plans.</summary>
    [HttpGet]
    public async Task<IActionResult> List(
        [FromQuery] WorkPlanStatus[]? status, [FromQuery] string? owner, [FromQuery] int page = 1, [FromQuery] int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        if (store is null) return NotEnabled();

        var all = string.Equals(owner, "all", StringComparison.OrdinalIgnoreCase);
        var other = !string.IsNullOrWhiteSpace(owner) && !string.Equals(owner, UserId, StringComparison.Ordinal);
        if (other && !MaySeeOthers) return PermissionRequired(LariPermissions.RunsReadAll);
        // Someone limited to a part of the company is listed their own plans, whatever owner they ask for.
        if (await OwnOnlyAsync(cancellationToken)) all = other = false;

        page = Math.Clamp(page, 1, 100_000);
        pageSize = Math.Clamp(pageSize, 1, WorkPlanQuery.MaxLimit);
        var query = new WorkPlanQuery(TenantId)
        {
            OwnerUserId = all ? null : other ? owner : UserId,
            Statuses = status,
            Offset = (page - 1) * pageSize,
            Limit = pageSize
        };
        IReadOnlyList<WorkPlan> plans;
        int total;
        if (accessChecks?.Any() == true && (all || other))
        {
            var shown = await ShownAsync(query, cancellationToken);
            total = shown.Count;
            plans = [.. shown.Skip(query.Offset).Take(pageSize)];
        }
        else
        {
            plans = await store.ListAsync(query, cancellationToken);
            total = await store.CountAsync(query, cancellationToken);
        }

        return Ok(new PlanListResponse([.. plans.Select(Summary)], page, pageSize, total, query.Offset + plans.Count < total));
    }

    // Another person's plan of a scope the caller does not reach is neither listed nor counted, so the filter runs before the page is cut.
    private async Task<List<WorkPlan>> ShownAsync(WorkPlanQuery query, CancellationToken cancellationToken)
    {
        var shown = new List<WorkPlan>();
        var reached = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var offset = 0; offset < MaxScopedScan; offset += WorkPlanQuery.MaxLimit)
        {
            var batch = await store!.ListAsync(query with { Offset = offset, Limit = WorkPlanQuery.MaxLimit }, cancellationToken);
            foreach (var plan in batch)
            {
                if (Owns(plan))
                {
                    shown.Add(plan);
                    continue;
                }

                var scope = plan.BrandId ?? string.Empty;
                if (!reached.TryGetValue(scope, out var may)) reached[scope] = may = await MayReadAsync(plan, cancellationToken);
                if (may) shown.Add(plan);
            }

            if (batch.Count < WorkPlanQuery.MaxLimit) break;
        }

        return shown;
    }

    private ValueTask<bool> MayReadAsync(WorkPlan plan, CancellationToken cancellationToken)
        => ApprovalAccess.MayReadWorkAsync(accessChecks, TenantId, UserId, plan.OwnerUserId, plan.BrandId,
            PermissionCeilings.FromPrincipal(User), cancellationToken);

    /// <summary>One plan with its tasks.</summary>
    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        var plan = await FindAsync(id, cancellationToken);
        return plan is null ? NotFound() : Ok(await DetailAsync(plan, cancellationToken));
    }

    /// <summary>The journal after a sequence, oldest first.</summary>
    [HttpGet("{id}/events")]
    public async Task<IActionResult> Events(string id, [FromQuery] long after = 0, CancellationToken cancellationToken = default)
    {
        if (store is null) return NotEnabled();
        if (await FindAsync(id, cancellationToken) is null) return NotFound();
        var events = await store.ListEventsAsync(TenantId, id, Math.Max(0, after), PlanConstants.MaxEventPage, cancellationToken);
        return Ok(events.Select(e => new PlanEventResponse(e.Sequence, e.Kind, e.At, e.Summary, e.TaskId, e.Actor, e.DataJson)));
    }

    /// <summary>Asks the planner for a plan. It answers 201 with a draft with problems, a plan to approve or a running one.</summary>
    [HttpPost]
    [Authorize(Policy = LariPermissions.PlansManage)]
    [EnableRateLimiting(LariRateLimitPolicyNames.RunsPolicy)]
    public async Task<IActionResult> Create([FromBody] CreatePlanRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        if (planner is null) return StatusCode(StatusCodes.Status501NotImplemented, new { code = "planner_unavailable", message = "No planner is registered." });
        if (!LariAuthorization.Has(User, LariPermissions.RunsExecute)) return PermissionRequired(LariPermissions.RunsExecute);

        var goal = request.Goal?.Trim() ?? string.Empty;
        if (goal.Length is 0 or > MaxGoalLength) return Invalid("invalid_goal", $"The goal needs 1 to {MaxGoalLength} characters.");
        if (request.Title?.Length > MaxTitleLength) return Invalid("invalid_title", $"The title is limited to {MaxTitleLength} characters.");

        if (request.PlannerAgentId is { } plannerId)
        {
            var agent = await agentRegistry.GetAsync(new AgentId(plannerId), TenantId, cancellationToken: cancellationToken);
            if (agent is null || !agent.IsEnabled || !AgentAccessPolicy.CanRun(User, agent))
            {
                return Invalid("assignee_not_allowed", "You may not use that agent.");
            }
        }

        // A request only lowers what the organization allows.
        PlanLimits? limits = null;
        if (request.Limits is { } asked)
        {
            var saved = settingsStore is null ? null : await settingsStore.GetAsync(TenantId, cancellationToken);
            var defaults = PlanSettings.Effective(TenantId, saved, Options).Defaults;
            limits = asked.Over(defaults).CappedBy(defaults);
            if (limits.Validate() is { } problem) return Invalid("invalid_limits", problem);
        }

        var plan = await planner.CreatePlanAsync(new PlanRequest(TenantId, UserId, goal)
        {
            Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim(),
            PlannerAgentId = request.PlannerAgentId,
            SessionId = request.SessionId?.ToString(),
            Limits = limits,
            BrandId = HttpContext?.Items.TryGetValue(PlanConstants.BrandPinItem, out var pin) == true ? pin as string : null,
            PermissionCeiling = PermissionCeilings.FromPrincipal(User)
        }, cancellationToken);

        return CreatedAtAction(nameof(Get), new { id = plan.Id }, await DetailAsync(plan, cancellationToken));
    }

    /// <summary>
    /// Approves the version the person reviewed. The caller needs <c>lari.plans.approve</c> and owns the plan; another user's plan
    /// also needs <c>lari.runs.manage_all</c>. Tool calls inside the tasks still ask one by one.
    /// </summary>
    [HttpPost("{id}/approve")]
    [Authorize(Policy = LariPermissions.PlansApprove)]
    public async Task<IActionResult> Approve(string id, [FromBody] ApprovePlanRequest request, CancellationToken cancellationToken)
    {
        // The scope a plan is pinned to never changes, so it is checked once before the write.
        if (accessChecks?.Any() == true && store is not null && await FindAsync(id, cancellationToken) is { } plan && MayChange(plan)
            && !await ApprovalAccess.MayApproveAsync(accessChecks, new ApprovalPreviewRequest(
                new ToolInvocationContext(plan.Id, string.Empty, "{}", new AgentRunId(Guid.Empty), TenantId)
                {
                    UserId = UserId,
                    BrandId = plan.BrandId,
                    PermissionCeiling = PermissionCeilings.FromPrincipal(User)
                }, plan.OwnerUserId), cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { message = ApprovalAccess.Refused });
        }

        return await ChangeAsync(id, request.Version, approved => new Change(
            Narrowed(approved.Approve(UserId, request.Version, Now)), PlanEventKind.Approved, "The plan was approved."), cancellationToken);
    }

    /// <summary>Rejects the plan; it goes back to draft.</summary>
    [HttpPost("{id}/reject")]
    [Authorize(Policy = LariPermissions.PlansApprove)]
    public Task<IActionResult> Reject(string id, [FromBody] RejectPlanRequest request, CancellationToken cancellationToken)
        => BadReason(request.Reason) is { } bad
            ? Task.FromResult(bad)
            : ChangeAsync(id, request.Version, plan => new Change(
                plan.Reject(request.Reason, Now), PlanEventKind.Rejected, $"The plan was rejected: {request.Reason}"), cancellationToken);

    /// <summary>
    /// Sends a draft, such as a rejected plan after its changes, for approval again. It always waits for a person; a draft with
    /// problems is refused.
    /// </summary>
    [HttpPost("{id}/submit")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public async Task<IActionResult> Submit(string id, [FromBody] ResumePlanRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        if (await FindAsync(id, cancellationToken) is { Status: WorkPlanStatus.Draft } draft
            && PlanValidator.Validate(draft, await ContextAsync(draft, [], cancellationToken)) is { Count: > 0 } problems)
        {
            return Invalid("plan_invalid", problems[0].Message);
        }

        return await ChangeAsync(id, request.ExpectedVersion, plan => new Change(
            plan.Submit(requiresApproval: true, Now), PlanEventKind.Validated, "Sent for approval again."), cancellationToken);
    }

    /// <summary>Pauses the plan.</summary>
    [HttpPost("{id}/pause")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public Task<IActionResult> Pause(string id, [FromBody] PausePlanRequest request, CancellationToken cancellationToken)
    {
        var mode = request.Mode ?? "drain";
        if (mode is not ("drain" or "now")) return Task.FromResult(Invalid("invalid_mode", "The mode is 'drain' or 'now'."));
        return ChangeAsync(id, request.ExpectedVersion, plan => new Change(
            plan.Pause(PlanPausedReason.User, mode == "now", Now), PlanEventKind.Paused,
            mode == "now" ? "Paused, stopping the running tasks." : "Paused; the running tasks finish."), cancellationToken);
    }

    /// <summary>Resumes a paused plan.</summary>
    [HttpPost("{id}/resume")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public Task<IActionResult> Resume(string id, [FromBody] ResumePlanRequest request, CancellationToken cancellationToken)
        => ChangeAsync(id, request.ExpectedVersion, plan =>
        {
            if (plan.PausedReason == PlanPausedReason.Budget && plan.RemainingUsd <= 0)
            {
                throw new PlanRuleException("cost_over_limit", "Raise the cost limit before resuming.");
            }

            return new Change(Narrowed(plan.Resume(Now)), PlanEventKind.Resumed, "Resumed.");
        }, cancellationToken);

    /// <summary>Cancels the plan and its unfinished tasks. The reason, and the body itself, are optional.</summary>
    [HttpPost("{id}/cancel")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public Task<IActionResult> Cancel(
        string id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] PlanCancelRequest? request, CancellationToken cancellationToken)
    {
        var reason = request?.Reason?.Trim() ?? string.Empty;
        if (reason.Length > 0 && BadReason(reason) is { } bad) return Task.FromResult(bad);
        return ChangeAsync(id, request?.ExpectedVersion, plan =>
        {
            var next = plan.Cancel(reason, Now);
            return new Change(next, PlanEventKind.Cancelled, reason.Length == 0 ? "Cancelled." : $"Cancelled: {reason}")
            {
                ChangedTaskIds = [.. next.Tasks.Where(t => plan.FindTask(t.Id)!.Status != t.Status).Select(t => t.Id)]
            };
        }, cancellationToken);
    }

    /// <summary>Changes tasks that have not started (or failed) and the limits; all or nothing.</summary>
    [HttpPatch("{id}")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public async Task<IActionResult> Edit(string id, [FromBody] EditPlanRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        if (request.Ops is not { Count: > 0 and <= MaxOperations }) return Invalid("invalid_operation", $"Send 1 to {MaxOperations} operations.");
        var plan = await FindAsync(id, cancellationToken);
        if (plan is null) return NotFound();
        if (!MayChange(plan)) return PermissionRequired(LariPermissions.RunsManageAll);
        if (plan.Version != request.ExpectedVersion) return Stale(plan);

        List<PlanOperation> operations;
        try
        {
            operations = [.. request.Ops.Select(op => ToOperation(op, plan))];
        }
        catch (PlanRuleException refused)
        {
            return Refused(plan, refused);
        }

        if (operations.FirstOrDefault(o => o.Limits is not null && o.Limits.CappedBy(Options.Ceiling) != o.Limits) is not null)
        {
            return Invalid("above_ceiling", "A limit is above what the installation allows.");
        }

        // The same rule as for a new plan: an edit may turn the advisor off or keep it, and only the organization chooses it.
        var chosen = operations.Select(o => o.Limits?.AdvisorModel).Where(model => model is not null && model != plan.Limits.AdvisorModel).ToList();
        if (chosen.Count > 0)
        {
            var saved = settingsStore is null ? null : await settingsStore.GetAsync(TenantId, cancellationToken);
            var allowed = PlanSettings.Effective(TenantId, saved, Options).Defaults.AdvisorModel;
            if (chosen.Any(model => model != allowed))
            {
                return Invalid("invalid_advisor", "Only the advisor of the organization's plan settings can be chosen.");
            }
        }

        var result = PlanEditor.Apply(plan, operations, Now, await ContextAsync(plan, operations, cancellationToken), allowLimits: true);
        if (!result.Succeeded) return Problems(result.Problems);
        if (operations.Any(o => o.Kind == PlanOperationKind.SetLimits))
        {
            var agents = await AgentsAsync(result.Plan.Tasks.Select(t => AgentOf(result.Plan, t)).OfType<Guid>(), cancellationToken);
            var executors = result.Plan.Tasks.Where(t => !PlanTransitions.IsSettled(t.Status)).Select(t => t.ModelOverride ?? (AgentOf(result.Plan, t) is { } agent
                ? agents.GetValueOrDefault(agent)?.ModelId
                : null));
            if (BadAdvisor(result.Plan.Limits.AdvisorModel, executors) is { } badAdvisor) return Invalid("invalid_advisor", badAdvisor);
        }

        var next = Narrowed(Reapproval(plan, result.Plan, operations));
        return await SaveAsync(plan, new Change(next, PlanEventKind.Edited, $"Edited: {string.Join(", ", request.Ops.Select(o => o.Op))}.")
        {
            ChangedTaskIds = result.ChangedTaskIds
        }, cancellationToken) ?? Stale(await store.GetAsync(TenantId, id, cancellationToken) ?? plan);
    }

    /// <summary>Does a task again, with changes when given; its current runs are stopped.</summary>
    [HttpPost("{id}/tasks/{taskId}/retry")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public async Task<IActionResult> Retry(string id, string taskId, [FromBody] RetryPlanTaskRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        var plan = await FindAsync(id, cancellationToken);
        if (plan is null) return NotFound();

        PlanForkPoint? fork = null;
        if (request.FromSequence is { } sequence)
        {
            if (!MayChange(plan)) return PermissionRequired(LariPermissions.RunsManageAll);
            if (request.Changes?.Assignee is not null)
            {
                return Invalid("fork_assignee", "Another assignee cannot carry on the run; redo the whole task.");
            }

            var last = plan.FindTask(taskId)?.Attempts.SelectMany(a => a.RunIds).Cast<Guid?>().LastOrDefault();
            if (last is not { } runId || runStore is null || eventStore is null) return Invalid("run_history_gone", "There is no run to repeat from.");
            var run = await runStore.GetAsync(new AgentRunId(runId), TenantId, cancellationToken);
            if (run is null || !AgentRunTransitions.IsTerminal(run.State))
            {
                return Invalid("run_not_forkable", "Only a finished run can be repeated from a step.");
            }

            var events = await eventStore.GetByRunAsync(TenantId, new AgentRunId(runId), 0, cancellationToken);
            if (run.ToolCallCheckpoint?.TranscriptJson is null || events.Count == 0)
            {
                return Invalid("run_history_gone", "What this run did is no longer kept.");
            }

            if (Lari.AI.Runtime.Runs.Application.RunForkPlan.CutTranscript([], events, new AgentRunId(runId), sequence) is null)
            {
                return Invalid("fork_inside_round", "Choose a step after all the tool calls of its round finished.");
            }

            fork = new PlanForkPoint(runId, sequence);
        }

        PlanOperation? edit = request.Changes is { } c
            ? new PlanOperation(PlanOperationKind.EditTask, taskId)
            {
                Title = c.Title, Instructions = c.Instructions, DoneWhen = c.DoneWhen, ModelOverride = c.ModelOverride,
                Effort = c.Effort, EstimatedUsd = c.EstimatedUsd
            }
            : null;
        List<PlanOperation> operations = [];
        if (edit is not null) operations.Add(edit);
        if (request.Changes?.Assignee is { } assignee) operations.Add(new PlanOperation(PlanOperationKind.Reassign, taskId) { Assignee = assignee });
        var context = await ContextAsync(plan, operations, cancellationToken);

        return await ChangeAsync(id, request.ExpectedVersion, current =>
        {
            var (task, runs) = TaskOf(current, taskId);
            if (current.IsTerminal) throw new PlanRuleException("invalid_transition", "The plan is finished.");
            var next = current.WithTask(task.Retry(Now), Now).RefreshReadiness();
            if (operations.Count > 0)
            {
                var result = PlanEditor.Apply(next, operations, Now, context);
                if (!result.Succeeded) throw new PlanRuleException(result.Problems[0].Code, result.Problems[0].Message);
                next = Reapproval(current, result.Plan, operations);
            }

            // After the edits, which also redo the task.
            if (fork is not null) next = next.WithTask(next.FindTask(taskId)! with { ForkFrom = fork }, Now);

            return new Change(Narrowed(next), PlanEventKind.TaskRetried, $"Task {task.Title} is done again.", taskId) { RunsToStop = runs };
        }, cancellationToken);
    }

    /// <summary>Marks a task done by hand.</summary>
    [HttpPost("{id}/tasks/{taskId}/complete")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public Task<IActionResult> Complete(string id, string taskId, [FromBody] CompletePlanTaskRequest request, CancellationToken cancellationToken)
    {
        if (BadReason(request.Reason) is { } bad) return Task.FromResult(bad);
        if (request.Summary?.Length > PlanConstants.MaxSummaryLength)
        {
            return Task.FromResult(Invalid("summary_too_long", $"The summary is limited to {PlanConstants.MaxSummaryLength} characters."));
        }

        return ChangeAsync(id, request.ExpectedVersion, plan =>
        {
            var (task, runs) = TaskOf(plan, taskId);
            if (plan.IsTerminal) throw new PlanRuleException("invalid_transition", "The plan is finished.");
            var next = plan.WithTask(task.CompleteManually(UserId, request.Reason, request.Summary, Now), Now).RefreshReadiness();
            return new Change(Unblocked(plan, task, next), PlanEventKind.Edited, $"Task {task.Title} was marked done: {request.Reason}", taskId) { RunsToStop = runs };
        }, cancellationToken);
    }

    /// <summary>Leaves out a task that is not running; its dependents go on.</summary>
    [HttpPost("{id}/tasks/{taskId}/skip")]
    [Authorize(Policy = LariPermissions.PlansManage)]
    public Task<IActionResult> Skip(string id, string taskId, [FromBody] PlanReasonRequest request, CancellationToken cancellationToken)
        => BadReason(request.Reason) is { } bad
            ? Task.FromResult(bad)
            : ChangeAsync(id, request.ExpectedVersion, plan =>
            {
                var (task, _) = TaskOf(plan, taskId);
                if (plan.IsTerminal) throw new PlanRuleException("invalid_transition", "The plan is finished.");
                var next = plan.WithTask(task.Skip(request.Reason, Now), Now).RefreshReadiness();
                return new Change(Unblocked(plan, task, next), PlanEventKind.Edited, $"Task {task.Title} was skipped: {request.Reason}", taskId);
            }, cancellationToken);

    /// <summary>
    /// A person's answer on a task waiting to be checked. With a human criterion, the person it names (or the plan owner) decides and the
    /// scheduler applies it; when the reviewer could not check, someone who may change the plan decides and it applies at once.
    /// </summary>
    [HttpPost("{id}/tasks/{taskId}/verify")]
    public async Task<IActionResult> Verify(string id, string taskId, [FromBody] VerifyPlanTaskRequest request, CancellationToken cancellationToken)
    {
        if (store is null) return NotEnabled();
        if (request.Decision is not ("approve" or "reject")) return Invalid("invalid_decision", "The decision is 'approve' or 'reject'.");
        var approved = request.Decision == "approve";
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length > MaxReasonLength || (!approved && reason.Length == 0))
        {
            return Invalid("reason_required", $"Rejecting needs a reason of up to {MaxReasonLength} characters.");
        }

        var plan = await FindAsync(id, cancellationToken);
        if (plan is null || plan.FindTask(taskId) is not { } found) return NotFound();
        if (!MayVerify(plan, found)) return PermissionRequired(LariPermissions.RunsManageAll);

        return await ChangeAsync(id, request.ExpectedVersion, current =>
        {
            var (task, _) = TaskOf(current, taskId);
            if (current.IsTerminal || !NeedsHumanCheck(task))
            {
                throw new PlanRuleException("invalid_transition", "The task is not waiting for a person.");
            }

            var next = task.RecordHumanDecision(new HumanDecision(approved, reason, UserId, Now));
            if (!task.DoneWhen.Any(check => check.Kind == DoneCheckKind.Human))
            {
                next = next.ApplyVerdict(
                    approved ? PlanVerdict.Satisfied : PlanVerdict.NeedsRevision,
                    [new CriterionVerdict("Checked by a person", approved, reason)], current.Limits.MaxAttemptsPerTask, Now);
            }

            return new Change(
                current.WithTask(next, Now).RefreshReadiness(), PlanEventKind.TaskVerified,
                $"Task {task.Title} was {(approved ? "approved" : "rejected")} by a person.", taskId);
        }, cancellationToken, mayChange: _ => true);
    }

    // A plan stopped only because of the failed task the person has just settled goes on. A pause by a person or by a limit, a
    // failed final check and anything else that still waits for someone stay paused.
    private WorkPlan Unblocked(WorkPlan before, PlanTask settled, WorkPlan after)
        => settled.Status == PlanTaskStatus.Failed && after.Status == WorkPlanStatus.Paused
            && after.PausedReason is PlanPausedReason.NeedsInput or PlanPausedReason.ReplansExhausted && before.FinalCheck is null
            && !after.Tasks.Any(t => t.Status is PlanTaskStatus.Failed or PlanTaskStatus.WaitingForInput || NeedsHumanCheck(t))
                ? after.Resume(Now)
                : after;

    // One change on the current plan. Without an expected version a concurrent write of the scheduler is read again and retried.
    private async Task<IActionResult> ChangeAsync(
        string id, long? expectedVersion, Func<WorkPlan, Change> apply, CancellationToken cancellationToken, Func<WorkPlan, bool>? mayChange = null)
    {
        if (store is null) return NotEnabled();
        var plan = await FindAsync(id, cancellationToken);
        for (var attempt = 1; plan is not null; attempt++)
        {
            if (!(mayChange ?? MayChange)(plan)) return PermissionRequired(LariPermissions.RunsManageAll);
            if (expectedVersion is { } expected && plan.Version != expected) return Stale(plan);

            Change change;
            try
            {
                change = apply(plan);
            }
            catch (PlanRuleException refused)
            {
                return Refused(plan, refused);
            }

            if (await SaveAsync(plan, change, cancellationToken) is { } saved) return saved;

            plan = await store.GetAsync(TenantId, id, cancellationToken);
            if (plan is not null && (attempt >= WriteRetries || expectedVersion is not null)) return Stale(plan);
        }

        return NotFound();
    }

    // Null when someone else wrote first.
    private async Task<IActionResult?> SaveAsync(WorkPlan read, Change change, CancellationToken cancellationToken)
    {
        if (await store!.TryUpdateAsync(change.Plan, read.Version, cancellationToken) is not { } stored) return null;

        // The change is stored: what follows is finished even when the caller goes away.
        await store.AppendEventAsync(
            new PlanEvent(TenantId, stored.Id, change.Kind, Now, change.Summary) { Actor = UserId, TaskId = change.TaskId }, CancellationToken.None);
        await StopRunsAsync(change.RunsToStop);
        if (notifier is not null)
        {
            try
            {
                await notifier.PlanUpdatedAsync(TenantId, stored.Id, stored.Version, change.ChangedTaskIds, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not announce a change of plan {PlanId}.", stored.Id);
            }
        }

        return Ok(await DetailAsync(stored, cancellationToken));
    }

    private async Task StopRunsAsync(IReadOnlyList<Guid> runIds)
    {
        if (runStore is null) return;
        foreach (var id in runIds)
        {
            var runId = new AgentRunId(id);
            try
            {
                var run = await runStore.GetAsync(runId, TenantId, CancellationToken.None);
                if (run is null || run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled
                    or AgentRunState.TimedOut or AgentRunState.Capped)
                {
                    continue;
                }

                if (AgentRunTransitions.IsPaused(run.State) && runtime is not null)
                {
                    await runtime.CancelWaitingRunAsync(runId, TenantId, CancellationToken.None);
                }
                else if (cancellations is not null)
                {
                    await cancellations.RequestCancellationAsync(runId, CancellationToken.None);
                }
            }
            catch (InvalidOperationException exception)
            {
                logger.LogWarning(exception, "Could not stop run {RunId} of a plan task.", id);
            }
        }
    }

    private bool MaySeeOthers
        => LariAuthorization.Has(User, LariPermissions.RunsReadAll) || LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    private bool Owns(WorkPlan plan) => string.Equals(plan.OwnerUserId, UserId, StringComparison.Ordinal);

    // Not yet asked counts as limited, so another person's plan is never managed by a route that skipped the question.
    private bool? _ownOnly;

    private async ValueTask<bool> OwnOnlyAsync(CancellationToken cancellationToken)
        => _ownOnly ??= await CompanyViewRestriction.AppliesAsync(restrictions, TenantId, UserId, cancellationToken);

    private bool ManagesOthers => (_ownOnly == false || restrictions?.Any() != true)
        && LariAuthorization.Has(User, LariPermissions.RunsManageAll);

    private bool MayChange(WorkPlan plan) => Owns(plan) || ManagesOthers;

    // A person named by a human criterion of a task that waits, by role or permission.
    private bool IsNamedChecker(PlanTask task)
        => NeedsHumanCheck(task) && task.DoneWhen.Any(check => check.Kind == DoneCheckKind.Human
            && (check.Permission is { } permission ? LariAuthorization.Has(User, permission) : check.Role is { } role && User.IsInRole(role)));

    private bool MayVerify(WorkPlan plan, PlanTask task)
    {
        var human = task.DoneWhen.Where(check => check.Kind == DoneCheckKind.Human).ToList();
        if (human.Count == 0) return MayChange(plan) && LariAuthorization.Has(User, LariPermissions.PlansManage);
        return IsNamedChecker(task) || (Owns(plan) && human.All(check => check.Role is null && check.Permission is null))
            || ManagesOthers;
    }

    private static bool NeedsHumanCheck(PlanTask task)
        => task.Status == PlanTaskStatus.Verifying && task.OpenAttempt is { HumanDecision: null } attempt
            && (attempt.Verdict == PlanVerdict.NeedsHuman || task.DoneWhen.Any(check => check.Kind == DoneCheckKind.Human));

    private async Task<WorkPlan?> FindAsync(string id, CancellationToken cancellationToken)
    {
        var plan = await store!.GetAsync(TenantId, id, cancellationToken);
        // Every route that reads or changes one plan passes here: outside the caller's scope it answers as a plan that does not exist.
        var ownOnly = await OwnOnlyAsync(cancellationToken);
        return plan is not null && (Owns(plan) || (!ownOnly && MaySeeOthers) || plan.Tasks.Any(IsNamedChecker))
            && await MayReadAsync(plan, cancellationToken) ? plan : null;
    }

    // Why the advisor cannot be saved: it advises nothing, or not the model of an agent the plan uses. Without rules, any is kept.
    private string? BadAdvisor(string? advisor, IEnumerable<string?> executors)
    {
        if (advisor is null || advisorRules?.Any() != true) return null;
        if (!advisorRules.Any(rules => rules.CanAdvise(advisor, null))) return $"{advisor} cannot be used as an advisor.";
        var refused = executors.FirstOrDefault(model => !string.IsNullOrWhiteSpace(model) && !advisorRules.Any(rules => rules.CanAdvise(advisor, model)));
        return refused is null ? null : $"{advisor} cannot advise {refused}, which a task of this plan uses.";
    }

    // A personal access token narrows the plan it acts on, never widens it.
    private WorkPlan Narrowed(WorkPlan plan)
        => plan with { PermissionCeiling = PermissionCeilings.Narrow(plan.PermissionCeiling, PermissionCeilings.FromPrincipal(User)) };

    // What was approved grows (new or different work, more money or time): someone who may approve has to see it again.
    private WorkPlan Reapproval(WorkPlan before, WorkPlan after, IReadOnlyList<PlanOperation> operations)
    {
        if (before.ApprovalMode == PlanApprovalMode.Never || LariAuthorization.Has(User, LariPermissions.PlansApprove)
            || after.Status is not (WorkPlanStatus.Running or WorkPlanStatus.Paused or WorkPlanStatus.Verifying))
        {
            return after;
        }

        var grows = after.Limits.MaxPlanCostUsd > before.Limits.MaxPlanCostUsd
            || after.Limits.MaxPlanDuration > before.Limits.MaxPlanDuration
            || (after.Limits.AdvisorModel is { } advisor && (advisor != before.Limits.AdvisorModel
                || after.Limits.AdvisorMaxUsesPerTask > before.Limits.AdvisorMaxUsesPerTask))
            || operations.Any(o => o.Kind is PlanOperationKind.AddTask or PlanOperationKind.EditTask
                or PlanOperationKind.SplitTask or PlanOperationKind.Reassign);
        return grows ? after.RequireNewApproval(Now) : after;
    }

    private static (PlanTask Task, IReadOnlyList<Guid> Runs) TaskOf(WorkPlan plan, string taskId)
    {
        var task = plan.FindTask(taskId) ?? throw new PlanRuleException("unknown_task", $"The plan has no task {taskId}.");
        return (task, task.OpenAttempt?.RunIds ?? []);
    }

    private static PlanOperation ToOperation(PlanOperationRequest request, WorkPlan plan)
    {
        var kind = request.Op switch
        {
            "add_task" => PlanOperationKind.AddTask,
            "edit_task" => PlanOperationKind.EditTask,
            "split_task" => PlanOperationKind.SplitTask,
            "reassign" => PlanOperationKind.Reassign,
            "skip_task" => PlanOperationKind.SkipTask,
            "set_dependencies" => PlanOperationKind.SetDependencies,
            "set_limits" => PlanOperationKind.SetLimits,
            _ => throw new PlanRuleException("unknown_operation", $"Unknown operation {request.Op}.")
        };
        return new PlanOperation(kind, request.TaskId)
        {
            Task = request.Task?.ToTask(),
            Subtasks = request.Subtasks?.Select(task => task.ToTask()).ToList(),
            Title = request.Title,
            Instructions = request.Instructions,
            DoneWhen = request.DoneWhen,
            ModelOverride = request.ModelOverride,
            Effort = request.Effort,
            EstimatedUsd = request.EstimatedUsd,
            Assignee = request.Assignee,
            DependsOn = request.DependsOn,
            Reason = request.Reason,
            Limits = request.Limits?.Over(plan.Limits)
        };
    }

    // Only agents the operations bring in are checked against the caller; the scheduler checks the owner again when a task runs.
    private async Task<PlanValidationContext> ContextAsync(WorkPlan plan, IReadOnlyList<PlanOperation> operations, CancellationToken cancellationToken)
    {
        var brought = operations
            .SelectMany(o => new[] { o.Task?.Assignee, o.Assignee }.Concat((o.Subtasks ?? []).Select(s => s.Assignee)))
            .Select(a => a?.Kind switch
            {
                PlanAssigneeKind.Agent => a.AgentId,
                PlanAssigneeKind.Self => plan.RequestingAgentId,
                _ => null
            })
            .OfType<Guid>()
            .ToHashSet();
        var agents = await AgentsAsync(brought.Concat(plan.Tasks.Select(t => AgentOf(plan, t)).OfType<Guid>()), cancellationToken);

        var risks = new Dictionary<string, ToolRisk?>(StringComparer.Ordinal);
        var checkedTools = plan.Tasks.SelectMany(t => t.DoneWhen)
            .Concat(operations.SelectMany(o => (o.DoneWhen ?? [])
                .Concat(o.Task?.DoneWhen ?? [])
                .Concat((o.Subtasks ?? []).SelectMany(s => s.DoneWhen))))
            .Where(check => check.Kind == DoneCheckKind.ToolCheck && !string.IsNullOrWhiteSpace(check.ToolName))
            .Select(check => check.ToolName!)
            .Distinct(StringComparer.Ordinal);
        if (toolRegistry is not null)
        {
            foreach (var name in checkedTools)
            {
                risks[name] = (await toolRegistry.GetDescriptorAsync(name, TenantId, cancellationToken))?.Risk;
            }
        }

        return new PlanValidationContext
        {
            CanUseAgent = id => !brought.Contains(id)
                || (agents.GetValueOrDefault(id) is { IsEnabled: true } agent && AgentAccessPolicy.CanRun(User, agent)),
            IsModelAllowed = (id, model) => agents.GetValueOrDefault(id) is not { } agent
                || model == agent.ModelId || agent.SelfDelegationModels.Contains(model),
            RiskOfTool = toolRegistry is null ? null : name => risks.GetValueOrDefault(name)
        };
    }

    private static Guid? AgentOf(WorkPlan plan, PlanTask task) => task.Assignee.Kind switch
    {
        PlanAssigneeKind.Agent => task.Assignee.AgentId,
        PlanAssigneeKind.Self => plan.RequestingAgentId,
        _ => null
    };

    private async Task<Dictionary<Guid, AgentDefinition?>> AgentsAsync(IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var agents = new Dictionary<Guid, AgentDefinition?>();
        foreach (var id in ids.Distinct())
        {
            agents[id] = await agentRegistry.GetAsync(new AgentId(id), TenantId, cancellationToken: cancellationToken);
        }

        return agents;
    }

    private static PlanSummaryResponse Summary(WorkPlan plan)
    {
        var live = plan.Tasks.Where(t => t.Status != PlanTaskStatus.Skipped).ToList();
        return new PlanSummaryResponse(
            plan.Id, plan.Title, plan.Goal, plan.Status, plan.Version, plan.PausedReason, plan.StatusReason, plan.OwnerUserId,
            plan.CreatedAt, plan.UpdatedAt, plan.StartedAt, plan.FinishedAt, plan.SpentUsd, plan.EstimatedUsd, plan.Limits.MaxPlanCostUsd,
            live.Count, live.Count(t => t.Status == PlanTaskStatus.Done),
            [.. plan.Tasks.Where(t => t.Status is PlanTaskStatus.WaitingForInput or PlanTaskStatus.Failed || NeedsHumanCheck(t)).Select(t => t.Title)],
            plan.BrandId);
    }

    private async Task<PlanDetailResponse> DetailAsync(WorkPlan plan, CancellationToken cancellationToken)
    {
        var agents = await AgentsAsync(plan.Tasks.Select(t => AgentOf(plan, t)).OfType<Guid>(), cancellationToken);
        var writes = new Dictionary<Guid, IReadOnlyList<string>?>();
        foreach (var (id, definition) in agents)
        {
            writes[id] = definition is null ? [] : await WriteToolsAsync(definition, cancellationToken);
        }

        var tasks = plan.Tasks.Select(task =>
        {
            var agent = AgentOf(plan, task) is { } id ? agents.GetValueOrDefault(id) : null;
            return new PlanTaskResponse(
                task.Id, task.Title, task.Instructions, task.DependsOn, task.Status,
                new PlanAssigneeResponse(task.Assignee.Kind, task.Assignee.AgentId, task.Assignee.Role, agent?.Name),
                agent is null ? [] : writes[agent.Id.Value],
                task.DoneWhen, task.EstimatedUsd, task.ModelOverride, task.Effort, task.ExclusiveResource, task.Outputs, task.Notes,
                task.Attempts, task.EffectsDone, task.ParentTaskId, task.SkippedReason, task.ManualCompletion,
                NeedsHumanCheck(task), NeedsHumanCheck(task) && MayVerify(plan, task));
        }).ToList();

        return new PlanDetailResponse(
            Summary(plan), plan.Limits, plan.ApprovalMode, plan.ApprovedBy, plan.ApprovedAt, plan.Outcome, tasks, plan.ReplanCount,
            plan.Problems, plan.FinalReport, plan.SessionId,
            CanManage: MayChange(plan) && LariAuthorization.Has(User, LariPermissions.PlansManage),
            CanApprove: MayChange(plan) && LariAuthorization.Has(User, LariPermissions.PlansApprove));
    }

    // Own tools and the ones skills grant. Null: the agent reaches more than can be listed, which is not the same as nothing.
    private async Task<IReadOnlyList<string>?> WriteToolsAsync(AgentDefinition agent, CancellationToken cancellationToken)
    {
        var names = agent.Tools.Where(tool => tool.Risk != ToolRisk.ReadOnly && !PlanToolNames.Contains(tool.Name) && !OwnMemoryToolNames.Contains(tool.Name))
            .Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var unknown = agent.AllowSelfDelegation || agent.DelegationTargets.Count > 0 || agent.SubAgents.Count > 0
            || agent.AutoDelegateToAllAgents || agent.DelegationMode != AgentDelegationMode.Explicit || agent.AllowCodeExecution
            || !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase);
        foreach (var binding in agent.SkillBindings.Where(binding => binding.IsEnabled))
        {
            if (skillCatalog is null || toolRegistry is null)
            {
                unknown = true;
                break;
            }

            var skill = await skillCatalog.GetAsync(binding.SkillKey, TenantId, cancellationToken);
            if (skill is not { IsEnabled: true }) continue;
            foreach (var name in skill.AllowedTools.Where(name => binding.ToolOverride?.Contains(name) != false))
            {
                var tool = await toolRegistry.GetDescriptorAsync(name, TenantId, cancellationToken);
                if (tool is not null && tool.Risk != ToolRisk.ReadOnly && !PlanToolNames.Contains(name) && !OwnMemoryToolNames.Contains(name)) names.Add(name);
            }
        }

        return names.Count == 0 && unknown ? null : [.. names.Order(StringComparer.Ordinal)];
    }

    private IActionResult? BadReason(string? reason)
        => string.IsNullOrWhiteSpace(reason) || reason.Length > MaxReasonLength
            ? Invalid("reason_required", $"A reason of 1 to {MaxReasonLength} characters is required.")
            : null;

    private ObjectResult NotEnabled()
        => StatusCode(StatusCodes.Status501NotImplemented, new { code = "plans_not_enabled", message = "Work plans are not enabled on this server." });

    private ObjectResult PermissionRequired(string permission)
        => StatusCode(StatusCodes.Status403Forbidden,
            new { code = "permission_required", permission, message = $"This action requires the permission '{permission}'." });

    private ConflictObjectResult Stale(WorkPlan current)
        => Conflict(new { code = "version_conflict", message = "The plan changed; read it again.", currentVersion = current.Version });

    private IActionResult Refused(WorkPlan plan, PlanRuleException refused) => refused.Code switch
    {
        "version_conflict" => Stale(plan),
        "invalid_transition" => Conflict(new { code = refused.Code, message = refused.Message, currentVersion = plan.Version }),
        _ => Invalid(refused.Code, refused.Message)
    };

    private IActionResult Invalid(string code, string message) => Problems([new PlanProblem(code, message)]);

    private IActionResult Problems(IReadOnlyList<PlanProblem> problems)
        => UnprocessableEntity(new { code = problems[0].Code, message = problems[0].Message, problems });
}
