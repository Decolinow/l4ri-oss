using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Plans.Planning;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Plans.Verification;

/// <summary>
/// The default <see cref="IPlanTaskVerifier"/>. A rubric is scored by an <see cref="IOutcomeEvaluator"/> that gets only the task and
/// the delivered output, as data; a tool check calls a read-only tool as the plan owner through the tool pipeline; artifacts are
/// counted; a human criterion waits for the decision stored on the attempt. A check that cannot finish never counts as passed.
/// </summary>
public sealed class PlanTaskVerifier(
    IChatClientProvider clients,
    IOutcomeEvaluator? evaluator = null,
    IToolRegistry? tools = null,
    IToolCallPipeline? pipeline = null,
    PlanPlanningOptions? options = null,
    IPricingService? pricing = null,
    ICostCalculator? calculator = null,
    IModelCallUsageRecorder? usageRecorder = null,
    IDefaultAgentProviderResolver? providers = null,
    ILogger<PlanTaskVerifier>? logger = null,
    IAgentRegistry? agents = null) : IPlanTaskVerifier
{
    private const int MaxOutputPerTask = 8000;
    private readonly IOutcomeEvaluator _evaluator = evaluator ?? new ChatClientOutcomeEvaluator(clients);
    private readonly PlanPlanningOptions _options = options ?? new PlanPlanningOptions();
    private readonly PlanCallAccounting _accounting = new(pricing, calculator, usageRecorder);

    /// <inheritdoc />
    public async ValueTask<PlanVerification> VerifyTaskAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(task);
        if (task.DoneWhen.Count == 0)
        {
            return new PlanVerification(PlanVerdict.NeedsHuman, [new("done", false, "The task has no done criterion.")]);
        }

        using var scope = PlanCallAccounting.Scope(plan.TenantId, plan.OwnerUserId, plan.SessionId, plan.Id);
        var results = new List<CheckResult>();
        foreach (var check in task.DoneWhen)
        {
            results.Add(check.Kind switch
            {
                DoneCheckKind.Rubric => await RubricAsync(
                    plan, new AgentOutcome(check.Criteria, 1, check.PassScore, check.MinCriterionScore, check.ChatClientName, check.ModelId),
                    $"{task.Title}\n{task.Instructions}\nDone when: {check.Description}", Deliverable(task, int.MaxValue),
                    task, cancellationToken).ConfigureAwait(false),
                DoneCheckKind.ToolCheck => await ToolAsync(plan, task, check, cancellationToken).ConfigureAwait(false),
                DoneCheckKind.Artifact => Artifacts(task, check),
                DoneCheckKind.Human => Human(task, check),
                _ => Single(PlanVerdict.Failed, Name(check), "Unknown kind of check.")
            });
        }

        return Combine(results);
    }

    /// <inheritdoc />
    public async ValueTask<PlanVerification> VerifyPlanAsync(WorkPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Outcome is null) return new PlanVerification(PlanVerdict.Satisfied, []);

        using var scope = PlanCallAccounting.Scope(plan.TenantId, plan.OwnerUserId, plan.SessionId, plan.Id);
        var deliverable = string.Join("\n\n", plan.Tasks.Where(t => t.Status != PlanTaskStatus.Skipped)
            .Select(t => $"## {t.Id} {t.Title}\n{Deliverable(t, MaxOutputPerTask)}"));
        // The whole plan has no assignee of its own: the last task an agent did stands for it.
        var last = plan.Tasks.LastOrDefault(t => t.Status != PlanTaskStatus.Skipped && t.Assignee.Kind != PlanAssigneeKind.Human);
        return Combine([await RubricAsync(plan, plan.Outcome, plan.Goal, deliverable, last, cancellationToken).ConfigureAwait(false)]);
    }

    private sealed record CheckResult(PlanVerdict Verdict, IReadOnlyList<CriterionVerdict> Criteria, decimal CostUsd = 0);

    private static CheckResult Single(PlanVerdict verdict, string criterion, string reason)
        => new(verdict, [new(criterion, verdict == PlanVerdict.Satisfied, reason)]);

    private static PlanVerification Combine(List<CheckResult> results)
    {
        PlanVerdict[] worstFirst = [PlanVerdict.Failed, PlanVerdict.NeedsRevision, PlanVerdict.Interrupted, PlanVerdict.NeedsHuman];
        var verdict = worstFirst.Where(v => results.Any(r => r.Verdict == v)).DefaultIfEmpty(PlanVerdict.Satisfied).First();
        return new PlanVerification(verdict, results.SelectMany(r => r.Criteria).ToList(), results.Sum(r => r.CostUsd));
    }

    private static string Name(DoneCheck check) => string.IsNullOrWhiteSpace(check.Description) ? check.Kind.ToString() : check.Description;

    private static string Deliverable(PlanTask task, int maxSummary)
    {
        if (task.Outputs is not { } outputs) return "(nothing was delivered)";
        var summary = outputs.Summary.Length > maxSummary
            ? outputs.Summary[..maxSummary] + "\n(cut here for length; the delivery goes on)"
            : outputs.Summary;
        return outputs.Artifacts.Count == 0
            ? summary
            : summary + "\nArtifacts: " + string.Join(", ", outputs.Artifacts.Select(a => $"{a.Kind} {a.Name ?? a.Id}"));
    }

    // The model of who did the task, when it is an agent whose model this host can call; an external backend's is not.
    private async Task<(string? Client, string Model)?> AssigneeModelAsync(
        WorkPlan plan, PlanTask? task, CancellationToken cancellationToken)
    {
        Guid? id = task?.Assignee.Kind switch
        {
            PlanAssigneeKind.Agent => task.Assignee.AgentId,
            PlanAssigneeKind.Self => plan.RequestingAgentId ?? plan.PlannerAgentId,
            _ => null
        };
        if (agents is null || id is not { } agentId) return null;

        var agent = await agents.GetAsync(new AgentId(agentId), plan.TenantId, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (agent is null || !string.Equals(agent.ExecutionKind, AgentExecutionKinds.Lari, StringComparison.OrdinalIgnoreCase)) return null;

        var model = task!.ModelOverride ?? agent.ModelId;
        return string.IsNullOrWhiteSpace(model) ? null : (agent.ChatClientName, model);
    }

    // The reviewer runs in its own context: on the model of the check, else of the plan, else of the assignee.
    private async Task<CheckResult> RubricAsync(
        WorkPlan plan, AgentOutcome outcome, string task, string deliverable, PlanTask? doneBy, CancellationToken cancellationToken)
    {
        var chatClient = outcome.ChatClientName;
        var model = !string.IsNullOrWhiteSpace(outcome.ModelId) ? outcome.ModelId
            : !string.IsNullOrWhiteSpace(plan.Limits.VerifierModel) ? plan.Limits.VerifierModel
            : null;
        // A check that names its own client gets the assignee's model only when the assignee is on that client.
        if (model is null && await AssigneeModelAsync(plan, doneBy, cancellationToken).ConfigureAwait(false) is { } own
            && (string.IsNullOrWhiteSpace(chatClient) || string.Equals(chatClient, own.Client, StringComparison.OrdinalIgnoreCase)))
        {
            model = own.Model;
            if (string.IsNullOrWhiteSpace(chatClient)) chatClient = own.Client;
        }

        var (client, resolvedModel) = await PlanModelTarget.ResolveAsync(
            _options, providers, plan.TenantId, chatClient, model ?? plan.Limits.PlannerModel, cancellationToken).ConfigureAwait(false);
        model = resolvedModel;
        var request = new OutcomeEvaluationRequest(
            plan.TenantId,
            PlanPlanningOptions.BuiltInAgent(plan.TenantId, model, client),
            task,
            deliverable,
            outcome with { ModelId = model });

        var cost = 0m;
        // One retry: a reviewer that keeps failing leaves the check to a person.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            OutcomeEvaluation evaluation;
            try
            {
                evaluation = await _evaluator.EvaluateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(exception, "The reviewer call of plan {PlanId} failed.", plan.Id);
                continue;
            }

            cost += await _accounting.ChargeAsync(
                evaluation.Provider ?? "unknown", evaluation.ModelId ?? model, evaluation.Usage, cancellationToken).ConfigureAwait(false);
            var scores = evaluation.Scores;
            if (scores.Count != outcome.Criteria.Count) continue;

            var passed = scores.Average(s => s.Score) >= outcome.PassScore && scores.All(s => s.Score >= outcome.MinCriterionScore);
            return new CheckResult(
                passed ? PlanVerdict.Satisfied : PlanVerdict.NeedsRevision,
                scores.Select(s => new CriterionVerdict(s.Criterion, passed || s.Score >= outcome.PassScore, s.Reason, s.Score)).ToList(),
                cost);
        }

        return new CheckResult(
            PlanVerdict.NeedsHuman, [new("review", false, "The reviewer did not give a result; check it by hand.")], cost);
    }

    private async Task<CheckResult> ToolAsync(WorkPlan plan, PlanTask task, DoneCheck check, CancellationToken cancellationToken)
    {
        var name = Name(check);
        if (tools is null || pipeline is null) return Single(PlanVerdict.NeedsHuman, name, "This host cannot run tool checks.");

        var descriptor = await tools.GetDescriptorAsync(check.ToolName ?? string.Empty, plan.TenantId, cancellationToken).ConfigureAwait(false);
        if (descriptor is not { Risk: ToolRisk.ReadOnly, EffectiveRequiresApproval: false })
        {
            return Single(PlanVerdict.Failed, name, $"The tool {check.ToolName} does not exist or is not read-only.");
        }

        var runIds = task.Attempts.Count > 0 ? task.Attempts[^1].RunIds : [];
        for (var attempt = 0; attempt < 2; attempt++)
        {
            // A new call id each time, so the step store never answers with an old result.
            var invocation = new ToolInvocationContext(
                "plan-check-" + Guid.NewGuid().ToString("N"), descriptor.Name, check.ArgumentsJson ?? "{}",
                runIds.Count > 0 ? new AgentRunId(runIds[^1]) : AgentRunId.Empty, plan.TenantId)
            {
                UserId = plan.OwnerUserId,
                SessionId = plan.SessionId ?? string.Empty,
                BrandId = plan.BrandId,
                PermissionCeiling = plan.PermissionCeiling
            };
            var prepared = await pipeline.PrepareAsync(
                new ToolCallRequest(invocation, ToolCallOrigin.DeterministicPlan) { VisibleToolNames = [descriptor.Name] },
                cancellationToken).ConfigureAwait(false);
            // The live descriptor of the pipeline is the authority on the risk.
            if (prepared.Status == ToolCallStatus.InvalidArguments || prepared.Descriptor is { Risk: not ToolRisk.ReadOnly })
            {
                return Single(PlanVerdict.Failed, name, prepared.Message ?? "The tool is not read-only.");
            }

            if (prepared.Status == ToolCallStatus.Limited) continue;
            if (prepared.Status != ToolCallStatus.Ready)
            {
                return Single(PlanVerdict.NeedsHuman, name, prepared.Message ?? "The tool call was refused.");
            }

            var call = await pipeline.InvokeAsync(prepared, cancellationToken).ConfigureAwait(false);
            if (call.Result.IsError) continue;
            return Expect(check, call.Result.StructuredContentJson ?? call.Result.Response);
        }

        return Single(PlanVerdict.NeedsHuman, name, "The tool did not answer; check it by hand.");
    }

    private static CheckResult Expect(DoneCheck check, string answer)
    {
        var name = Name(check);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(answer);
        }
        catch (JsonException)
        {
            return Single(PlanVerdict.NeedsHuman, name, "The tool did not answer with JSON.");
        }

        using (document)
        {
            var found = Find(document.RootElement, check.JsonPath ?? "$");
            var passed = found is { } value && check.Expectation switch
            {
                ToolCheckExpectation.Equals => string.Equals(
                    value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(), check.ExpectedValue,
                    StringComparison.Ordinal),
                ToolCheckExpectation.CountAtLeast => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() >= check.MinCount,
                _ => value.ValueKind != JsonValueKind.Null
            };
            return Single(passed ? PlanVerdict.Satisfied : PlanVerdict.NeedsRevision, name,
                passed ? "The tool shows it." : $"{check.ToolName} does not show what is expected at {check.JsonPath}.");
        }
    }

    // Dot and index paths only: $.items[0].status
    private static JsonElement? Find(JsonElement element, string path)
    {
        foreach (var part in path.TrimStart('$').Split(['.', '['], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.EndsWith(']'))
            {
                if (element.ValueKind != JsonValueKind.Array || !int.TryParse(part[..^1], out var index)
                    || index < 0 || index >= element.GetArrayLength())
                {
                    return null;
                }

                element = element[index];
            }
            else if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(part, out element))
            {
                return null;
            }
        }

        return element;
    }

    private static CheckResult Artifacts(PlanTask task, DoneCheck check)
    {
        var count = task.Outputs?.Artifacts.Count(a => a.Kind == check.ArtifactKind) ?? 0;
        return Single(count >= check.MinCount ? PlanVerdict.Satisfied : PlanVerdict.NeedsRevision, Name(check),
            $"{count} of {check.MinCount} {check.ArtifactKind} artifacts delivered.");
    }

    private static CheckResult Human(PlanTask task, DoneCheck check)
        => (task.Attempts.Count > 0 ? task.Attempts[^1].HumanDecision : null) is { } decision
            ? Single(decision.Approved ? PlanVerdict.Satisfied : PlanVerdict.NeedsRevision, Name(check), decision.Reason)
            : Single(PlanVerdict.NeedsHuman, Name(check), "Waiting for a person.");
}
