using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Plans.Planning;

namespace Lari.AI.Runtime.Plans.Tools;

/// <summary>
/// The plan tools of the planner (<c>plan_list_agents</c>, <c>plan_create</c>, <c>plan_update</c>), of the assignee of a task
/// (<c>task_report</c>, <c>task_note</c>) and of both (<c>plan_read</c>). The run decides what a call may see: a run listed in an
/// attempt of a task reaches that task only; any other run reaches a plan only as its planner or as the agent that asked for it,
/// and always only plans of the run's own user. Anything else answers exactly like an id that does not exist. None of them approves a
/// plan or a tool call.
/// </summary>
public sealed class PlanModelTools(
    IWorkPlanStore store,
    IPlanSettingsStore settings,
    IRunStore runs,
    IAgentRegistry agents,
    IAgentAccessPolicy access,
    IToolRegistry tools,
    PlanOptions? options = null,
    TimeProvider? time = null,
    IPlanUpdateNotifier? notifier = null)
{
    private const int MaxWriteTries = 5;
    private const int MaxArtifacts = 50;
    private const double ReapprovalChangedShare = 0.3;

    private DateTimeOffset Now => (time ?? TimeProvider.System).GetUtcNow();

    /// <summary>The <c>plan_list_agents</c> tool.</summary>
    [LariTool(
        "plan_list_agents", Annotation = "Listing agents for the plan",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute, LariPermissions.PlansManage])]
    [Description("Lists the agents the plan owner may use as assignees: agentId, name, description, allowed models, the highest risk of "
        + "their tools and whether they accept copies of themselves.")]
    public async Task<string> ListAgents(ToolInvocationContext context, CancellationToken cancellationToken = default)
    {
        if (await RunAsync(context, cancellationToken).ConfigureAwait(false) is null) return PlanToolText.NotFound;

        var usable = await UsableAgentsAsync(context, cancellationToken).ConfigureAwait(false);
        var items = new List<object>();
        var length = 0;
        foreach (var agent in usable.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            var item = new
            {
                agentId = agent.Id.Value,
                name = PlanToolText.Clip(agent.Name, 80),
                description = PlanToolText.Clip(agent.Description, 200),
                models = ModelsOf(agent),
                maxRisk = (await RiskOfAsync(agent, context.TenantId, cancellationToken).ConfigureAwait(false)).ToString(),
                acceptsSelf = agent.AllowSelfDelegation
            };
            length += PlanToolText.Serialize(item).Length + 1;
            if (length > PlanToolText.MaxCharacters - 200) break;
            items.Add(item);
        }

        return PlanToolText.Serialize(new { agents = items, cut = items.Count < usable.Count ? $"{items.Count} of {usable.Count} agents shown." : null });
    }

    /// <summary>The <c>plan_create</c> tool.</summary>
    [LariTool(
        "plan_create", Annotation = "Writing the plan",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute, LariPermissions.PlansManage])]
    [Description("Creates and validates a work plan. When it is invalid nothing is stored and the problems are returned per task: fix them "
        + "and call again. Task: id, title, instructions, dependsOn, assignee {kind: agent|self|human, agentId, role}, doneWhen (at least one: "
        + "{kind: rubric|tool_check|artifact|human, description, criteria [{name, description}], passScore, toolName, argumentsJson, jsonPath, "
        + "expectation: exists|equals|count_at_least, expectedValue, artifactKind: file|media|record, minCount, role}), estimatedUsd, "
        + "exclusiveResource, model, effort.")]
    public async Task<string> Create(
        ToolInvocationContext context,
        [Description("The name a person reads.")] string title,
        [Description("What the plan has to achieve.")] string goal,
        [Description("The tasks.")] IReadOnlyList<PlanTaskInput> tasks,
        [Description("Optional rubric of the whole plan: {criteria: [{name, description}]}.")] PlanOutcomeInput? outcome = null,
        CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(context, cancellationToken).ConfigureAwait(false);
        // A run that works on a task never writes plans.
        if (run is null || await store.FindByRunAsync(context.TenantId, context.RunId.Value, cancellationToken).ConfigureAwait(false) is not null)
        {
            return PlanToolText.NotFound;
        }

        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(goal))
        {
            return PlanToolText.Error("invalid_input", "A plan needs a title and a goal.");
        }

        var effective = PlanSettings.Effective(
            context.TenantId, await settings.GetAsync(context.TenantId, cancellationToken).ConfigureAwait(false),
            options ?? new PlanOptions());
        var now = Now;
        WorkPlan plan;
        try
        {
            plan = new WorkPlan(WorkPlan.NewId(), context.TenantId, context.UserId, PlanToolText.Clip(title.Trim(), 200), goal, run.AgentId.Value, now)
            {
                SessionId = string.IsNullOrWhiteSpace(context.SessionId) ? null : context.SessionId,
                // A delegated planner was asked by the agent above it.
                RequestingAgentId = run.DelegationChain.Count > 1 ? run.DelegationChain[^2].Value : null,
                RequestingRunId = context.RunId.Value,
                BrandId = context.BrandId,
                Limits = effective.Defaults,
                ApprovalMode = effective.ApprovalMode,
                PermissionCeiling = context.PermissionCeiling,
                InputOrigin = context.InputOrigin,
                Outcome = outcome is null ? null : new AgentOutcome(PlanToolInputReader.Criteria(outcome.Criteria)),
                Tasks = (tasks ?? []).Select(PlanToolInputReader.Task).ToList()
            };
        }
        catch (PlanRuleException refused)
        {
            return PlanToolText.Error(refused.Code, refused.Message);
        }

        var usable = await UsableAgentsAsync(context, cancellationToken).ConfigureAwait(false);
        var validation = await ValidationAsync(context, plan.Tasks.SelectMany(t => t.DoneWhen), usable, cancellationToken).ConfigureAwait(false);
        var problems = PlanValidator.Validate(plan, validation);
        if (problems.Count > 0) return PlanToolText.Problems("invalid_plan", problems);

        plan = plan with { EstimatedUsd = plan.Tasks.Sum(t => t.EstimatedUsd) };
        plan = plan.Submit(await RequiresApprovalAsync(plan, usable, cancellationToken).ConfigureAwait(false), now);
        plan = await store.CreateAsync(plan, cancellationToken).ConfigureAwait(false);
        await JournalAsync(plan, context, PlanEventKind.Created, $"Plan created with {plan.Tasks.Count} tasks.", null, null, cancellationToken).ConfigureAwait(false);
        await NotifyAsync(plan, [.. plan.Tasks.Select(t => t.Id)], cancellationToken).ConfigureAwait(false);
        return Summary(plan);
    }

    /// <summary>The <c>plan_update</c> tool.</summary>
    [LariTool(
        "plan_update", Annotation = "Changing the plan",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute, LariPermissions.PlansManage])]
    [Description("Changes the unfinished tasks of a plan, all or nothing. A task that is running, being checked, done, skipped or cancelled "
        + "is never changed. A change may send the plan back for approval. ops: {op: add_task|edit_task|split_task|reassign|skip_task|set_dependencies, "
        + "taskId, task, subtasks, title, instructions, doneWhen, model, effort, estimatedUsd, assignee, dependsOn, reason}; tasks as in plan_create.")]
    public async Task<string> Update(
        ToolInvocationContext context,
        [Description("The plan.")] string planId,
        [Description("The version from plan_read.")] long expectedVersion,
        [Description("Why the plan changes.")] string reason,
        [Description("The changes, in order.")] IReadOnlyList<PlanOperationInput> ops,
        CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(context, cancellationToken).ConfigureAwait(false);
        if (run is null || string.IsNullOrWhiteSpace(planId)
            || await store.FindByRunAsync(context.TenantId, context.RunId.Value, cancellationToken).ConfigureAwait(false) is not null
            || await store.GetAsync(context.TenantId, planId, cancellationToken).ConfigureAwait(false) is not { } plan
            || plan.OwnerUserId != context.UserId
            || plan.PlannerAgentId != run.AgentId.Value)
        {
            return PlanToolText.NotFound;
        }

        if (string.IsNullOrWhiteSpace(reason) || ops is not { Count: > 0 })
        {
            return PlanToolText.Error("invalid_input", "A change needs a reason and at least one operation.");
        }

        if (plan.Version != expectedVersion) return VersionConflict(plan.Version);

        var now = Now;
        var submitted = plan.Status is not (WorkPlanStatus.Drafting or WorkPlanStatus.Draft);
        if (submitted && !plan.IsTerminal && plan.ReplanCount >= plan.Limits.MaxReplans)
        {
            if (plan.Status is WorkPlanStatus.Running or WorkPlanStatus.Verifying)
            {
                var paused = await store.TryUpdateAsync(
                    plan.Pause(PlanPausedReason.ReplansExhausted, stopRunning: false, now), expectedVersion, cancellationToken).ConfigureAwait(false);
                if (paused is not null)
                {
                    await JournalAsync(paused, context, PlanEventKind.LimitReached, "The plan was changed as many times as allowed.", null, null, cancellationToken).ConfigureAwait(false);
                    await NotifyAsync(paused, [], cancellationToken).ConfigureAwait(false);
                }
            }

            return PlanToolText.Error("replans_exhausted", "The plan was changed as many times as allowed; a person has to decide.");
        }

        List<PlanOperation> operations;
        try
        {
            operations = ops.Select(PlanToolInputReader.Operation).ToList();
        }
        catch (PlanRuleException refused)
        {
            return PlanToolText.Error(refused.Code, refused.Message);
        }

        var usable = await UsableAgentsAsync(context, cancellationToken).ConfigureAwait(false);
        var checks = plan.Tasks.SelectMany(t => t.DoneWhen)
            .Concat(operations.SelectMany(o => (o.DoneWhen ?? [])
                .Concat(o.Task?.DoneWhen ?? [])
                .Concat(o.Subtasks?.SelectMany(s => s.DoneWhen) ?? [])));
        var validation = await ValidationAsync(context, checks, usable, cancellationToken).ConfigureAwait(false);
        var edit = PlanEditor.Apply(plan, operations, now, validation);
        if (!edit.Succeeded) return PlanToolText.Problems("invalid_change", edit.Problems);

        var next = edit.Plan;
        try
        {
            if (!submitted)
            {
                next = next.Submit(await RequiresApprovalAsync(next, usable, cancellationToken).ConfigureAwait(false), now);
            }
            else
            {
                next = next with { ReplanCount = plan.ReplanCount + 1 };
                if (plan.Status != WorkPlanStatus.AwaitingApproval
                    && await NeedsNewApprovalAsync(plan, next, edit.ChangedTaskIds.Count, usable, cancellationToken).ConfigureAwait(false))
                {
                    next = next.RequireNewApproval(now);
                }
                else if (next.Status == WorkPlanStatus.Verifying && !next.Tasks.All(t => PlanTransitions.IsSettled(t.Status)))
                {
                    next = next.ReturnToRunning(now);
                }
            }
        }
        catch (PlanRuleException refused)
        {
            return PlanToolText.Error(refused.Code, refused.Message);
        }

        if (await store.TryUpdateAsync(next, expectedVersion, cancellationToken).ConfigureAwait(false) is not { } stored)
        {
            var current = await store.GetAsync(context.TenantId, planId, cancellationToken).ConfigureAwait(false);
            return current is null ? PlanToolText.NotFound : VersionConflict(current.Version);
        }

        await JournalAsync(
            stored, context, PlanEventKind.Replanned, PlanToolText.Clip(reason.Trim(), 500), null,
            PlanToolText.Serialize(new { changedTaskIds = edit.ChangedTaskIds }), cancellationToken).ConfigureAwait(false);
        await NotifyAsync(stored, edit.ChangedTaskIds, cancellationToken).ConfigureAwait(false);
        return Summary(stored);
    }

    /// <summary>The <c>plan_read</c> tool.</summary>
    [LariTool(
        "plan_read", Annotation = "Reading the plan",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute, LariPermissions.PlansRead])]
    [Description("Reads a compact picture of a work plan: status, tasks, output summaries, limits and spend, at most 6000 characters. "
        + "While working on a task it shows that task only.")]
    public async Task<string> Read(
        ToolInvocationContext context,
        [Description("The plan; default: the plan of this run.")] string? planId = null,
        [Description("One task in detail.")] string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        var run = await RunAsync(context, cancellationToken).ConfigureAwait(false);
        if (run is null) return PlanToolText.NotFound;

        var own = await store.FindByRunAsync(context.TenantId, context.RunId.Value, cancellationToken).ConfigureAwait(false);
        if (own is not null)
        {
            return own.Plan.OwnerUserId != context.UserId
                || (!string.IsNullOrWhiteSpace(planId) && planId != own.Plan.Id)
                || (!string.IsNullOrWhiteSpace(taskId) && taskId != own.Task.Id)
                    ? PlanToolText.NotFound
                    : PlanToolText.Detail(own.Plan, own.Task);
        }

        var plan = string.IsNullOrWhiteSpace(planId)
            ? (await store.ListAsync(new WorkPlanQuery(context.TenantId) { OwnerUserId = context.UserId, Limit = 50 }, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(p => p.RequestingRunId == context.RunId.Value)
            : await store.GetAsync(context.TenantId, planId, cancellationToken).ConfigureAwait(false);
        if (plan is null || plan.OwnerUserId != context.UserId
            || (plan.PlannerAgentId != run.AgentId.Value && plan.RequestingAgentId != run.AgentId.Value))
        {
            return PlanToolText.NotFound;
        }

        if (string.IsNullOrWhiteSpace(taskId)) return PlanToolText.Overview(plan);
        return plan.FindTask(taskId) is { } task ? PlanToolText.Detail(plan, task) : PlanToolText.NotFound;
    }

    /// <summary>The <c>task_report</c> tool.</summary>
    [LariTool(
        "task_report", Annotation = "Reporting the task",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Delivers the result of the plan task this run works on: a summary (at most 4000 characters) and the artifacts. "
        + "It does not finish the task: someone else checks it after the run ends.")]
    public async Task<string> Report(
        ToolInvocationContext context,
        [Description("What was delivered.")] string summary,
        [Description("The artifacts: {kind: file|media|record, id, name, mediaType}.")] IReadOnlyList<PlanArtifactInput>? artifacts = null,
        [Description("An optional note for a later attempt, at most 500 characters.")] string? notes = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(summary)) return PlanToolText.Error("invalid_input", "The report needs a summary.");
        if (artifacts is { Count: > MaxArtifacts }) return PlanToolText.Error("invalid_input", $"A report takes at most {MaxArtifacts} artifacts.");

        List<PlanArtifactRef> delivered;
        try
        {
            delivered = (artifacts ?? []).Select(a => string.IsNullOrWhiteSpace(a?.Id)
                ? throw PlanToolInputReader.Invalid("Every artifact needs an id.")
                : new PlanArtifactRef(PlanToolInputReader.ArtifactKind(a.Kind), a.Id, a.Name, a.MediaType)).ToList();
        }
        catch (PlanRuleException refused)
        {
            return PlanToolText.Error(refused.Code, refused.Message);
        }

        return await ChangeOwnTaskAsync(
            context,
            (task, now) =>
            {
                var reported = task.Report(new PlanTaskOutputs(summary) { Artifacts = delivered });
                return string.IsNullOrWhiteSpace(notes) ? reported : reported.AddNote(notes, now);
            },
            PlanEventKind.TaskReported, "reported", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The <c>task_note</c> tool.</summary>
    [LariTool(
        "task_note", Annotation = "Noting progress",
        Risk = ToolRisk.ReadOnly,
        RequiredPermissions = [LariPermissions.ToolsExecute])]
    [Description("Keeps a durable progress note (at most 500 characters) on the plan task this run works on; a later attempt reads it.")]
    public Task<string> Note(
        ToolInvocationContext context,
        [Description("The note.")] string text,
        CancellationToken cancellationToken = default)
        => ChangeOwnTaskAsync(
            context,
            (task, now) => PlanTransitions.IsActive(task.Status)
                ? task.AddNote(text ?? string.Empty, now)
                : throw new PlanRuleException("task_not_running", $"Task {task.Id} is not running."),
            null, "noted", cancellationToken);

    private async Task<string> ChangeOwnTaskAsync(
        ToolInvocationContext context, Func<PlanTask, DateTimeOffset, PlanTask> change, PlanEventKind? kind, string done,
        CancellationToken cancellationToken)
    {
        if (await RunAsync(context, cancellationToken).ConfigureAwait(false) is null) return NoTask();

        long version = 0;
        for (var attempt = 0; attempt < MaxWriteTries; attempt++)
        {
            var own = await store.FindByRunAsync(context.TenantId, context.RunId.Value, cancellationToken).ConfigureAwait(false);
            if (own is null || own.Plan.OwnerUserId != context.UserId) return NoTask();
            // Only the run that works on the task now writes to it, never one of an earlier attempt.
            if (own.Task.OpenAttempt is not { RunIds.Count: > 0 } open || open.RunIds[^1] != context.RunId.Value)
            {
                return PlanToolText.Error("stale_run", "Another run works on this task now; nothing was stored.");
            }

            var now = Now;
            WorkPlan next;
            try
            {
                next = own.Plan.WithTask(change(own.Task, now), now);
            }
            catch (PlanRuleException refused)
            {
                return PlanToolText.Error(refused.Code, refused.Message);
            }

            version = own.Plan.Version;
            if (await store.TryUpdateAsync(next, version, cancellationToken).ConfigureAwait(false) is { } stored)
            {
                if (kind is { } eventKind)
                {
                    await JournalAsync(stored, context, eventKind, $"Task {own.Task.Id} {done}.", own.Task.Id, null, cancellationToken).ConfigureAwait(false);
                }

                await NotifyAsync(stored, [own.Task.Id], cancellationToken).ConfigureAwait(false);
                return PlanToolText.Serialize(new { taskId = own.Task.Id, result = done });
            }
        }

        return VersionConflict(version);
    }

    private static string NoTask() => PlanToolText.Error("no_plan_task", "This run does not work on a plan task.");

    private static string VersionConflict(long current)
        => PlanToolText.Serialize(new { error = "version_conflict", message = "The plan changed; read it again.", currentVersion = current });

    private static string Summary(WorkPlan plan)
        => PlanToolText.Serialize(new
        {
            planId = plan.Id,
            status = plan.Status.ToString(),
            version = plan.Version,
            tasks = plan.Tasks.Count,
            estimatedUsd = plan.EstimatedUsd
        });

    // The run is the source of truth for the agent that calls; the call carries no trusted agent.
    private async Task<AgentRun?> RunAsync(ToolInvocationContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserId)) return null;
        var run = await runs.GetAsync(context.RunId, context.TenantId, cancellationToken).ConfigureAwait(false);
        return run is not null && run.TenantId == context.TenantId ? run : null;
    }

    private async Task<Dictionary<Guid, AgentDefinition>> UsableAgentsAsync(ToolInvocationContext context, CancellationToken cancellationToken)
    {
        var usable = new Dictionary<Guid, AgentDefinition>();
        foreach (var agent in await agents.ListAsync(context.TenantId, cancellationToken).ConfigureAwait(false))
        {
            if (agent.IsEnabled && await access.CanRunAsync(agent, context.TenantId, context.UserId, cancellationToken).ConfigureAwait(false))
            {
                usable[agent.Id.Value] = agent;
            }
        }

        return usable;
    }

    private static IReadOnlyList<string> ModelsOf(AgentDefinition agent)
        => new[] { agent.ModelId }.Concat(agent.SelfDelegationModels)
            .OfType<string>()
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private async Task<ToolRisk> RiskOfAsync(AgentDefinition agent, string tenantId, CancellationToken cancellationToken)
    {
        var live = new Dictionary<string, ToolDescriptor?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in agent.Tools)
        {
            live[tool.Name] = await tools.GetDescriptorAsync(tool.Name, tenantId, cancellationToken).ConfigureAwait(false);
        }

        return PlanDirectory.RiskOf(agent, name => live.GetValueOrDefault(name));
    }

    private async Task<PlanValidationContext> ValidationAsync(
        ToolInvocationContext context, IEnumerable<DoneCheck> checks, Dictionary<Guid, AgentDefinition> usable,
        CancellationToken cancellationToken)
    {
        var risks = new Dictionary<string, ToolRisk?>(StringComparer.Ordinal);
        foreach (var name in checks.Where(c => c.Kind == DoneCheckKind.ToolCheck && !string.IsNullOrWhiteSpace(c.ToolName)).Select(c => c.ToolName!).Distinct().ToList())
        {
            risks[name] = (await tools.GetDescriptorAsync(name, context.TenantId, cancellationToken).ConfigureAwait(false))?.Risk;
        }

        return new PlanValidationContext
        {
            CanUseAgent = usable.ContainsKey,
            IsModelAllowed = (id, model) => usable.TryGetValue(id, out var agent) && ModelsOf(agent).Contains(model, StringComparer.Ordinal),
            RiskOfTool = name => risks.GetValueOrDefault(name)
        };
    }

    private static IEnumerable<Guid> AssigneeAgents(WorkPlan plan)
        => plan.Tasks.Where(t => t.Status != PlanTaskStatus.Skipped)
            .Select(t => t.Assignee.Kind switch
            {
                PlanAssigneeKind.Agent => t.Assignee.AgentId,
                PlanAssigneeKind.Self => plan.RequestingAgentId,
                _ => null
            })
            .OfType<Guid>()
            .Distinct();

    private async Task<bool> AnyWritesAsync(
        IEnumerable<Guid> agentIds, string tenantId, Dictionary<Guid, AgentDefinition> usable, CancellationToken cancellationToken)
    {
        foreach (var id in agentIds)
        {
            if (!usable.TryGetValue(id, out var agent)
                || await RiskOfAsync(agent, tenantId, cancellationToken).ConfigureAwait(false) != ToolRisk.ReadOnly)
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> RequiresApprovalAsync(WorkPlan plan, Dictionary<Guid, AgentDefinition> usable, CancellationToken cancellationToken)
        => PlanApprovalPolicy.RequiresApproval(
            plan.ApprovalMode,
            await AnyWritesAsync(AssigneeAgents(plan), plan.TenantId, usable, cancellationToken).ConfigureAwait(false),
            plan.Tasks.Any(t => t.Assignee.Kind == PlanAssigneeKind.Human),
            plan.EstimatedUsd,
            plan.Limits.AutoApproveUnderUsd);

    // A replan asks again when it costs more than was approved, brings in an agent that writes, or changes more than 30% of the tasks.
    private async Task<bool> NeedsNewApprovalAsync(
        WorkPlan before, WorkPlan after, int changedTasks, Dictionary<Guid, AgentDefinition> usable, CancellationToken cancellationToken)
    {
        if (before.ApprovalMode == PlanApprovalMode.Never) return false;

        var approved = before.ApprovedEstimateUsd
            ?? (before.ApprovalMode == PlanApprovalMode.WhenRisky ? before.Limits.AutoApproveUnderUsd : before.EstimatedUsd);
        return after.EstimatedUsd > approved
            || changedTasks > before.Tasks.Count * ReapprovalChangedShare
            || await AnyWritesAsync(AssigneeAgents(after).Except(AssigneeAgents(before)), after.TenantId, usable, cancellationToken).ConfigureAwait(false);
    }

    private async Task JournalAsync(
        WorkPlan plan, ToolInvocationContext context, PlanEventKind kind, string summary, string? taskId, string? dataJson,
        CancellationToken cancellationToken)
        => await store.AppendEventAsync(
            new PlanEvent(plan.TenantId, plan.Id, kind, Now, summary) { TaskId = taskId, Actor = context.UserId, DataJson = dataJson },
            cancellationToken).ConfigureAwait(false);

    private ValueTask NotifyAsync(WorkPlan plan, IReadOnlyList<string> changedTaskIds, CancellationToken cancellationToken)
        => notifier?.PlanUpdatedAsync(plan.TenantId, plan.Id, plan.Version, changedTaskIds, cancellationToken) ?? ValueTask.CompletedTask;
}
