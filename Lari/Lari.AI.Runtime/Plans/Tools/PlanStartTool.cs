using System.ComponentModel;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Plans.Tools;

/// <summary>
/// <c>plan_start</c>: an agent with <see cref="AgentDefinition.AllowPlans"/> asks the planner for a work plan. It does not wait for
/// the plan to finish, and the plan still waits for its own approval.
/// </summary>
public sealed class PlanStartTool(
    IPlanPlanner planner,
    IRunStore runs,
    IAgentRegistry agents,
    IPlanSettingsStore settings,
    PlanOptions? options = null)
{
    private const int MaxGoalCharacters = 4000;

    /// <summary>The <c>plan_start</c> tool.</summary>
    [LariTool(
        AgentDefinition.PlanStartToolName, Annotation = "Planning the work",
        Risk = ToolRisk.Write,
        RequiredPermissions = [LariPermissions.ToolsExecute, LariPermissions.PlansManage])]
    [Description("Asks the planner to split a long piece of work into a work plan of checked tasks. Returns the planId and status at once: "
        + "Draft (it has problems), AwaitingApproval (a person has to approve it) or Running. Do not wait or poll for the plan to finish. "
        + "The plan has a screen: give the person the returned link and say the plan is also listed under Plans in the menu.")]
    public async Task<string> Start(
        ToolInvocationContext context,
        [Description("What the plan has to achieve, with every constraint the planner needs; it does not see this conversation.")] string goal,
        [Description("A short title.")] string? title = null,
        [Description("Lower limits than the organization's defaults: maxCostUsd, maxDurationMinutes, maxTasks, maxParallelTasks.")] PlanLimitsInput? limits = null,
        CancellationToken cancellationToken = default)
    {
        var run = string.IsNullOrWhiteSpace(context.UserId) ? null : await runs.GetAsync(context.RunId, context.TenantId, cancellationToken).ConfigureAwait(false);
        var agent = run is null ? null : await agents.GetAsync(run.AgentId, context.TenantId, AgentDraftVersions.PinOf(run.VersionId), cancellationToken).ConfigureAwait(false);
        if (agent is not { AllowPlans: true })
        {
            return PlanToolText.Error("plans_not_allowed", "This agent may not start work plans.");
        }

        if (string.IsNullOrWhiteSpace(goal) || goal.Length > MaxGoalCharacters)
        {
            return PlanToolText.Error("invalid_input", $"The goal needs 1 to {MaxGoalCharacters} characters.");
        }

        PlanLimits? lowered = null;
        if (limits is not null)
        {
            var defaults = PlanSettings.Effective(
                context.TenantId, await settings.GetAsync(context.TenantId, cancellationToken).ConfigureAwait(false),
                options ?? new PlanOptions()).Defaults;
            var asked = defaults with
            {
                MaxPlanCostUsd = limits.MaxCostUsd ?? defaults.MaxPlanCostUsd,
                MaxPlanDuration = limits.MaxDurationMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : defaults.MaxPlanDuration,
                MaxTasks = limits.MaxTasks ?? defaults.MaxTasks,
                MaxParallelTasks = limits.MaxParallelTasks ?? defaults.MaxParallelTasks
            };
            lowered = asked.CappedBy(defaults);
            if (lowered.Validate() is { } problem) return PlanToolText.Error("invalid_limits", problem);
        }

        try
        {
            var plan = await planner.CreatePlanAsync(
                new PlanRequest(context.TenantId, context.UserId, goal)
                {
                    Title = string.IsNullOrWhiteSpace(title) ? null : PlanToolText.Clip(title.Trim(), 200),
                    SessionId = string.IsNullOrWhiteSpace(context.SessionId) ? null : context.SessionId,
                    RequestingAgentId = agent.Id.Value,
                    RequestingRunId = context.RunId.Value,
                    Limits = lowered,
                    BrandId = context.BrandId,
                    PermissionCeiling = context.PermissionCeiling,
                    InputOrigin = context.InputOrigin
                },
                cancellationToken).ConfigureAwait(false);
            return PlanToolText.Serialize(new
            {
                planId = plan.Id,
                link = "/plans/" + Uri.EscapeDataString(plan.Id),
                status = plan.Status.ToString(),
                tasks = plan.Tasks.Count,
                estimatedUsd = plan.EstimatedUsd,
                problems = plan.Problems.Count == 0 ? null : plan.Problems.Take(10).Select(p => new { taskId = p.TaskId, code = p.Code, message = p.Message })
            });
        }
        catch (PlanRuleException refused)
        {
            return PlanToolText.Error(refused.Code, refused.Message);
        }
    }
}
