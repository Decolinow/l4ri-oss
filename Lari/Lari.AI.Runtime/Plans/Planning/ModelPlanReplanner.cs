using System.Text;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Plans.Scheduling;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>
/// The default <see cref="IPlanReplanner"/>: the planner model gets a snapshot of the plan and the reasons and proposes operations,
/// which are checked with <see cref="PlanEditor"/> (only unfinished tasks) before they are returned. It does not store anything.
/// </summary>
public sealed class ModelPlanReplanner(
    IChatClientProvider clients,
    IAgentRegistry agents,
    IAgentAccessPolicy access,
    IToolRegistry? tools = null,
    PlanPlanningOptions? options = null,
    IPricingService? pricing = null,
    ICostCalculator? calculator = null,
    IModelCallUsageRecorder? usageRecorder = null,
    TimeProvider? clock = null,
    IDefaultAgentProviderResolver? providers = null,
    PlanSchedulingOptions? scheduling = null) : IPlanReplanner
{
    private readonly PlanPlanningOptions _options = options ?? new PlanPlanningOptions();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<PlanReplan> ReplanAsync(
        WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(causes);
        if (plan.IsTerminal) return new PlanReplan([], "The plan is finished.");
        if (plan.ReplanCount >= plan.Limits.MaxReplans) return new PlanReplan([], "The plan was changed as many times as allowed.");
        if (plan.RemainingUsd <= 0) return new PlanReplan([], "The plan has no budget left.");

        using var scope = PlanCallAccounting.Scope(plan.TenantId, plan.OwnerUserId, plan.SessionId, plan.Id);
        var directory = await PlanDirectory.LoadAsync(agents, access, tools, plan.TenantId, plan.OwnerUserId, cancellationToken)
            .ConfigureAwait(false);
        var caller = new PlanModelCaller(clients, new PlanCallAccounting(pricing, calculator, usageRecorder), _options);
        List<ChatMessage> messages =
        [
            new(ChatRole.System, ModelPlanPlanner.Instructions("PlanReplannerInstructions.md") + "\n" + ReasonRule(scheduling?.ReportLanguage)),
            new(ChatRole.User, Snapshot(plan, causes) + "\n\n" + directory.Describe())
        ];

        var (client, model) = await PlanModelTarget.ResolveAsync(
            _options, providers, plan.TenantId, null, plan.Limits.PlannerModel, cancellationToken).ConfigureAwait(false);
        var spent = 0m;
        var lastProblem = "The planner did not answer with readable changes.";
        for (var round = 0; round <= _options.MaxCorrections; round++)
        {
            var (text, cost) = await caller.CallAsync(
                messages, PlanModelContract.ReplanFormat, plan.TenantId, model, client, cancellationToken)
                .ConfigureAwait(false);
            spent += cost;
            IReadOnlyList<PlanProblem> problems = [new("unreadable_changes", "The planner did not answer with readable changes.")];
            if (PlanModelCaller.ReadObject(text) is { } answer)
            {
                var operations = PlanModelContract.ReadOperations(answer);
                var reason = PlanModelContract.Text(answer, "reason");
                if (operations.Count == 0) return new PlanReplan([], reason, CostUsd: spent);
                var edit = PlanEditor.Apply(plan, operations, _clock.GetUtcNow(), directory.ValidationContext());
                var loosened = PlanQuantities.Loosened(plan, operations).ToList();
                if (edit.Succeeded && loosened.Count == 0)
                {
                    var approval = PlanReplanApproval.IsRequired(
                        plan, edit.Plan, edit.ChangedTaskIds, a => directory.Writes(a, plan.RequestingAgentId));
                    return new PlanReplan(operations, reason, approval, spent);
                }

                problems = [.. edit.Problems, .. loosened];
            }

            lastProblem = problems[0].Message;
            messages.Add(new(ChatRole.User, "These changes were refused. Fix them and reply with all the operations again:\n"
                + string.Join('\n', problems.Select(p => $"- {(p.TaskId is null ? string.Empty : p.TaskId + ": ")}{p.Message}"))));
        }

        return new PlanReplan([], "No valid change was proposed: " + lastProblem, CostUsd: spent);
    }

    // People read the reason in the plan's timeline, where task ids mean nothing.
    private static string ReasonRule(string? language)
        => $"- People read \"reason\": write it, and the titles and instructions you change, in {(language?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true ? "Brazilian Portuguese" : "English")}, "
            + "and name a task by its title, never by its id.";

    private static string Snapshot(WorkPlan plan, IReadOnlyList<PlanReplanCause> causes)
    {
        var marker = Guid.NewGuid().ToString("N");
        var text = new StringBuilder()
            .Append($"Goal:\n<{marker}>\n{plan.Goal}\n</{marker}>\n")
            .Append($"Limits: at most {plan.Limits.MaxTasks} tasks, {plan.RemainingUsd} USD left.\n\nTasks:\n<{marker}>\n");
        foreach (var task in plan.Tasks)
        {
            var assignee = task.Assignee.Kind switch
            {
                PlanAssigneeKind.Agent => $"agent {task.Assignee.AgentId}",
                PlanAssigneeKind.Human => $"human {task.Assignee.Role}",
                _ => "self"
            };
            text.Append($"{task.Id} [{task.Status}] {task.Title} ({assignee}; after {string.Join(", ", task.DependsOn)}; "
                + $"estimate {task.EstimatedUsd} USD; attempts {task.Attempts.Count})\n  Instructions: {Cut(task.Instructions, 500)}\n"
                + $"  Done when: {string.Join(" | ", task.DoneWhen.Select(c => $"{c.Kind}: {c.Description}"))}\n");
            foreach (var verdict in task.Attempts.LastOrDefault()?.VerdictReasons.Where(v => !v.Passed) ?? [])
            {
                text.Append($"  Failed check: {verdict.Criterion}: {Cut(verdict.Reason, 300)}\n");
            }

            if (task.Outputs is { } outputs) text.Append($"  Output: {Cut(outputs.Summary, 500)}\n");
            foreach (var effect in task.EffectsDone) text.Append($"  Already written: {effect.ToolName}: {Cut(effect.Summary, 200)}\n");
        }

        text.Append($"</{marker}>\n\nReasons:\n<{marker}>\n");
        foreach (var cause in causes) text.Append($"- {cause.Trigger} {cause.TaskId}: {Cut(cause.Detail, 1000)}\n");
        return text.Append($"</{marker}>").ToString();
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
