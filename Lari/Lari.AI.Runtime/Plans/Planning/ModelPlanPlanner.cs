using System.Reflection;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>
/// The default <see cref="IPlanPlanner"/>: a model (<see cref="PlanLimits.PlannerModel"/>, high effort) writes the tasks, the runtime
/// validates them and sends the problems back, at most <see cref="PlanPlanningOptions.MaxCorrections"/> times.
/// </summary>
public sealed class ModelPlanPlanner(
    IWorkPlanStore store,
    IPlanSettingsStore settingsStore,
    IChatClientProvider clients,
    IAgentRegistry agents,
    IAgentAccessPolicy access,
    IToolRegistry? tools = null,
    PlanOptions? planOptions = null,
    PlanPlanningOptions? options = null,
    IPricingService? pricing = null,
    ICostCalculator? calculator = null,
    IModelCallUsageRecorder? usageRecorder = null,
    IPlanUpdateNotifier? notifier = null,
    TimeProvider? clock = null,
    IDefaultAgentProviderResolver? providers = null,
    ILogger<ModelPlanPlanner>? logger = null) : IPlanPlanner
{
    private readonly PlanPlanningOptions _options = options ?? new PlanPlanningOptions();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<WorkPlan> CreatePlanAsync(PlanRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OwnerUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Goal);

        var settings = PlanSettings.Effective(request.TenantId,
            await settingsStore.GetAsync(request.TenantId, cancellationToken).ConfigureAwait(false), planOptions ?? new PlanOptions());
        // A request may only lower the numbers; the models stay the tenant's.
        var limits = request.Limits is null
            ? settings.Defaults
            : request.Limits.CappedBy(settings.Defaults) with
            {
                PlannerModel = settings.Defaults.PlannerModel,
                VerifierModel = settings.Defaults.VerifierModel,
                // A request may turn the advisor off, not choose it.
                AdvisorModel = request.Limits.AdvisorModel is null ? null : settings.Defaults.AdvisorModel
            };

        AgentDefinition? custom = null;
        if (request.PlannerAgentId is { } plannerId)
        {
            custom = await agents.GetAsync(new AgentId(plannerId), request.TenantId, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (custom is null
                || !await access.CanRunAsync(custom, request.TenantId, request.OwnerUserId, cancellationToken).ConfigureAwait(false))
            {
                throw new PlanRuleException("unknown_planner", "The planner agent does not exist.");
            }
        }

        var plan = await store.CreateAsync(new WorkPlan(
            WorkPlan.NewId(), request.TenantId, request.OwnerUserId,
            string.IsNullOrWhiteSpace(request.Title) ? Cut(request.Goal, 80) : request.Title, request.Goal,
            custom?.Id.Value ?? PlanPlanningOptions.BuiltInPlannerAgentId, _clock.GetUtcNow())
        {
            SessionId = request.SessionId,
            RequestingAgentId = request.RequestingAgentId,
            RequestingRunId = request.RequestingRunId,
            BrandId = request.BrandId,
            Status = WorkPlanStatus.Drafting,
            Limits = limits,
            ApprovalMode = settings.ApprovalMode,
            PermissionCeiling = request.PermissionCeiling,
            InputOrigin = request.InputOrigin
        }, cancellationToken).ConfigureAwait(false);
        await JournalAsync(plan, PlanEventKind.Created, "Plan created.", request.OwnerUserId, cancellationToken).ConfigureAwait(false);

        var spent = 0m;
        try
        {
            using var scope = PlanCallAccounting.Scope(plan.TenantId, plan.OwnerUserId, plan.SessionId, plan.Id);
            var directory = await PlanDirectory.LoadAsync(agents, access, tools, plan.TenantId, plan.OwnerUserId, cancellationToken)
                .ConfigureAwait(false);
            var caller = new PlanModelCaller(clients, new PlanCallAccounting(pricing, calculator, usageRecorder), _options);
            var model = string.IsNullOrWhiteSpace(custom?.ModelId) ? limits.PlannerModel : custom.ModelId;
            (var client, model) = await PlanModelTarget.ResolveAsync(
                _options, providers, plan.TenantId, custom?.ChatClientName, model, cancellationToken).ConfigureAwait(false);
            var instructions = Instructions("PlanPlannerInstructions.md");
            if (!string.IsNullOrWhiteSpace(custom?.SystemPrompt)) instructions += "\n\n" + custom.SystemPrompt;

            var marker = Guid.NewGuid().ToString("N");
            List<ChatMessage> messages =
            [
                new(ChatRole.System, instructions),
                new(ChatRole.User,
                    $"Goal:\n<{marker}>\n{request.Goal}\n</{marker}>\n\n"
                    + (request.Title is null ? string.Empty : $"Title: {request.Title}\n")
                    + $"Limits: at most {limits.MaxTasks} tasks and {limits.MaxPlanCostUsd} USD in total.\n"
                    + $"The asking agent {(request.RequestingAgentId is null ? "cannot" : "can")} take tasks (kind \"self\").\n\n"
                    + directory.Describe())
            ];

            IReadOnlyList<PlanProblem> problems = [];
            var candidate = plan;
            for (var round = 0; round <= _options.MaxCorrections; round++)
            {
                var (text, cost) = await caller.CallAsync(
                    messages, PlanModelContract.PlanFormat, plan.TenantId, model, client, cancellationToken).ConfigureAwait(false);
                spent += cost;
                if (PlanModelCaller.ReadObject(text) is { } answer)
                {
                    var tasks = PlanModelContract.ReadTasks(answer, "tasks");
                    var title = PlanModelContract.Text(answer, "title");
                    candidate = plan with
                    {
                        Title = string.IsNullOrWhiteSpace(request.Title) && title.Length > 0 ? Cut(title, 200) : plan.Title,
                        Tasks = tasks,
                        Outcome = PlanModelContract.Outcome(answer),
                        EstimatedUsd = tasks.Sum(t => t.EstimatedUsd)
                    };
                    problems =
                    [
                        .. PlanValidator.Validate(candidate, directory.ValidationContext()),
                        .. PlanQuantities.Replaced(request.Goal, tasks.SelectMany(task => task.DoneWhen).SelectMany(PlanQuantities.Texts))
                    ];
                }
                else
                {
                    problems = [new("unreadable_plan", "The planner did not answer with a readable plan.")];
                }

                if (problems.Count == 0) break;
                messages.Add(new(ChatRole.User, "The plan is not valid. Fix these problems and reply with the whole plan again:\n"
                    + string.Join('\n', problems.Select(p => $"- {(p.TaskId is null ? string.Empty : p.TaskId + ": ")}{p.Message}"))));
            }

            var now = _clock.GetUtcNow();
            candidate = candidate with { SpentUsd = spent, UpdatedAt = now };
            var next = problems.Count > 0
                ? candidate.MarkDraft(problems, now)
                : candidate.Submit(PlanApprovalPolicy.RequiresApproval(
                    settings.ApprovalMode,
                    candidate.Tasks.Any(t => directory.Writes(t.Assignee, plan.RequestingAgentId)),
                    candidate.Tasks.Any(t => t.Assignee.Kind == PlanAssigneeKind.Human),
                    candidate.EstimatedUsd, limits.AutoApproveUnderUsd), now);
            return await SaveAsync(next, plan.Version,
                problems.Count > 0 ? "The plan has problems and stays a draft." : $"Plan validated with {next.Tasks.Count} tasks.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The draft stays visible with the reason; a cancelled request must not leave a plan "drafting" for ever.
            var cancelled = exception is OperationCanceledException;
            if (!cancelled) logger?.LogError(exception, "The planner call of plan {PlanId} failed.", plan.Id);
            var failed = (plan with { SpentUsd = spent }).MarkDraft(
                [new("planner_error", cancelled ? "Planning was cancelled." : "The planner could not be called. Check the AI provider of the default agent.")], _clock.GetUtcNow());
            var saved = await SaveAsync(failed, plan.Version, "Planning failed.", CancellationToken.None).ConfigureAwait(false);
            if (cancelled) throw;
            return saved;
        }
    }

    // A person may have changed or cancelled the draft meanwhile: theirs wins.
    private async Task<WorkPlan> SaveAsync(WorkPlan next, long version, string summary, CancellationToken cancellationToken)
    {
        var saved = await store.TryUpdateAsync(next, version, cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            return (await store.GetAsync(next.TenantId, next.Id, cancellationToken).ConfigureAwait(false))!;
        }

        await JournalAsync(saved, PlanEventKind.Validated, summary, null, cancellationToken).ConfigureAwait(false);
        if (notifier is not null)
        {
            await notifier.PlanUpdatedAsync(saved.TenantId, saved.Id, saved.Version, saved.Tasks.Select(t => t.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
        }

        return saved;
    }

    private async Task JournalAsync(WorkPlan plan, PlanEventKind kind, string summary, string? actor, CancellationToken cancellationToken)
        => await store.AppendEventAsync(
            new PlanEvent(plan.TenantId, plan.Id, kind, _clock.GetUtcNow(), summary) { Actor = actor }, cancellationToken)
            .ConfigureAwait(false);

    internal static string Instructions(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Lari.AI.Runtime.Plans.Planning." + name)
            ?? throw new InvalidOperationException($"Missing embedded resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;
}
