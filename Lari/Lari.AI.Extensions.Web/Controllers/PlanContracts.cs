using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Api.Controllers;

/// <summary>Some of the limits of a plan; a null value keeps the one it applies to.</summary>
public sealed record PlanLimitsRequest
{
    /// <summary>See <see cref="PlanLimits.MaxPlanCostUsd"/>.</summary>
    public decimal? MaxPlanCostUsd { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxPlanDuration"/>.</summary>
    public TimeSpan? MaxPlanDuration { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxTasks"/>.</summary>
    public int? MaxTasks { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxParallelTasks"/>.</summary>
    public int? MaxParallelTasks { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxAttemptsPerTask"/>.</summary>
    public int? MaxAttemptsPerTask { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxContinuationsPerAttempt"/>.</summary>
    public int? MaxContinuationsPerAttempt { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxInfraRetries"/>.</summary>
    public int? MaxInfraRetries { get; init; }
    /// <summary>See <see cref="PlanLimits.MaxReplans"/>.</summary>
    public int? MaxReplans { get; init; }
    /// <summary>See <see cref="PlanLimits.TaskStallTimeout"/>.</summary>
    public TimeSpan? TaskStallTimeout { get; init; }
    /// <summary>See <see cref="PlanLimits.QuestionTimeout"/>.</summary>
    public TimeSpan? QuestionTimeout { get; init; }
    /// <summary>See <see cref="PlanLimits.PlannerModel"/>.</summary>
    public string? PlannerModel { get; init; }
    /// <summary>See <see cref="PlanLimits.VerifierModel"/>.</summary>
    public string? VerifierModel { get; init; }
    /// <summary>See <see cref="PlanLimits.AutoApproveUnderUsd"/>.</summary>
    public decimal? AutoApproveUnderUsd { get; init; }
    /// <summary>See <see cref="PlanLimits.AdvisorModel"/>; an empty string turns the advisor off.</summary>
    public string? AdvisorModel { get; init; }
    /// <summary>See <see cref="PlanLimits.AdvisorMaxUsesPerTask"/>.</summary>
    public int? AdvisorMaxUsesPerTask { get; init; }

    /// <summary><paramref name="current"/> with the given values.</summary>
    public PlanLimits Over(PlanLimits current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with
        {
            MaxPlanCostUsd = MaxPlanCostUsd ?? current.MaxPlanCostUsd,
            MaxPlanDuration = MaxPlanDuration ?? current.MaxPlanDuration,
            MaxTasks = MaxTasks ?? current.MaxTasks,
            MaxParallelTasks = MaxParallelTasks ?? current.MaxParallelTasks,
            MaxAttemptsPerTask = MaxAttemptsPerTask ?? current.MaxAttemptsPerTask,
            MaxContinuationsPerAttempt = MaxContinuationsPerAttempt ?? current.MaxContinuationsPerAttempt,
            MaxInfraRetries = MaxInfraRetries ?? current.MaxInfraRetries,
            MaxReplans = MaxReplans ?? current.MaxReplans,
            TaskStallTimeout = TaskStallTimeout ?? current.TaskStallTimeout,
            QuestionTimeout = QuestionTimeout ?? current.QuestionTimeout,
            PlannerModel = PlannerModel ?? current.PlannerModel,
            VerifierModel = VerifierModel ?? current.VerifierModel,
            AutoApproveUnderUsd = AutoApproveUnderUsd ?? current.AutoApproveUnderUsd,
            AdvisorModel = AdvisorModel is null ? current.AdvisorModel : string.IsNullOrWhiteSpace(AdvisorModel) ? null : AdvisorModel.Trim(),
            AdvisorMaxUsesPerTask = AdvisorMaxUsesPerTask ?? current.AdvisorMaxUsesPerTask
        };
    }
}

/// <summary>Body of <c>POST api/lari/plans</c>.</summary>
public sealed record CreatePlanRequest(string Goal, string? Title = null, Guid? PlannerAgentId = null, Guid? SessionId = null, PlanLimitsRequest? Limits = null);

/// <summary>Body of approve: the version the person reviewed.</summary>
public sealed record ApprovePlanRequest(long Version);

/// <summary>Body of reject.</summary>
public sealed record RejectPlanRequest(long Version, string Reason);

/// <summary>Body of pause: <c>drain</c> (default) lets the running tasks finish, <c>now</c> stops them.</summary>
public sealed record PausePlanRequest(string? Mode = null, long? ExpectedVersion = null);

/// <summary>Body of resume.</summary>
public sealed record ResumePlanRequest(long? ExpectedVersion = null);

/// <summary>Body of cancel and skip.</summary>
public sealed record PlanReasonRequest(string Reason, long? ExpectedVersion = null);

/// <summary>The optional body of a cancellation.</summary>
public sealed record PlanCancelRequest(string? Reason = null, long? ExpectedVersion = null);

/// <summary>Body of complete.</summary>
public sealed record CompletePlanTaskRequest(string Reason, string? Summary = null, long? ExpectedVersion = null);

/// <summary>Body of verify: <c>approve</c> or <c>reject</c>.</summary>
public sealed record VerifyPlanTaskRequest(string Decision, string? Reason = null, long? ExpectedVersion = null);

/// <summary>What to change in a task before doing it again.</summary>
public sealed record PlanTaskChangesRequest(
    string? Title = null, string? Instructions = null, IReadOnlyList<DoneCheck>? DoneWhen = null, string? ModelOverride = null,
    ReasoningEffort? Effort = null, decimal? EstimatedUsd = null, PlanAssignee? Assignee = null);

/// <summary>
/// Body of retry. With <c>FromSequence</c> (an event of the last run of the task) what that run did up to the step is kept and the rest
/// is done again.
/// </summary>
public sealed record RetryPlanTaskRequest(PlanTaskChangesRequest? Changes = null, long? FromSequence = null, long? ExpectedVersion = null);

/// <summary>A task written by a request.</summary>
public sealed record PlanTaskRequest(string Id, string Title, string Instructions, PlanAssignee Assignee)
{
    /// <summary>Dependencies.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }
    /// <summary>Done criteria.</summary>
    public IReadOnlyList<DoneCheck>? DoneWhen { get; init; }
    /// <summary>Model override.</summary>
    public string? ModelOverride { get; init; }
    /// <summary>Reasoning effort.</summary>
    public ReasoningEffort? Effort { get; init; }
    /// <summary>Exclusive resource.</summary>
    public string? ExclusiveResource { get; init; }
    /// <summary>Estimated cost.</summary>
    public decimal EstimatedUsd { get; init; }

    internal PlanTask ToTask() => new(Id, Title, Instructions, Assignee)
    {
        DependsOn = DependsOn ?? [],
        DoneWhen = DoneWhen ?? [],
        ModelOverride = ModelOverride,
        Effort = Effort,
        ExclusiveResource = ExclusiveResource,
        EstimatedUsd = EstimatedUsd
    };
}

/// <summary>
/// One change of <c>PATCH api/lari/plans/{id}</c>. <c>Op</c> is <c>add_task</c>, <c>edit_task</c>, <c>split_task</c>, <c>reassign</c>,
/// <c>skip_task</c>, <c>set_dependencies</c> or <c>set_limits</c>.
/// </summary>
public sealed record PlanOperationRequest(string Op, string? TaskId = null)
{
    /// <summary>add_task.</summary>
    public PlanTaskRequest? Task { get; init; }
    /// <summary>split_task.</summary>
    public IReadOnlyList<PlanTaskRequest>? Subtasks { get; init; }
    /// <summary>edit_task.</summary>
    public string? Title { get; init; }
    /// <summary>edit_task.</summary>
    public string? Instructions { get; init; }
    /// <summary>edit_task.</summary>
    public IReadOnlyList<DoneCheck>? DoneWhen { get; init; }
    /// <summary>edit_task.</summary>
    public string? ModelOverride { get; init; }
    /// <summary>edit_task.</summary>
    public ReasoningEffort? Effort { get; init; }
    /// <summary>edit_task.</summary>
    public decimal? EstimatedUsd { get; init; }
    /// <summary>reassign.</summary>
    public PlanAssignee? Assignee { get; init; }
    /// <summary>set_dependencies.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }
    /// <summary>skip_task.</summary>
    public string? Reason { get; init; }
    /// <summary>set_limits.</summary>
    public PlanLimitsRequest? Limits { get; init; }
}

/// <summary>Body of <c>PATCH api/lari/plans/{id}</c>: all the changes or none.</summary>
public sealed record EditPlanRequest(long ExpectedVersion, IReadOnlyList<PlanOperationRequest> Ops);

/// <summary>A plan in the list.</summary>
public sealed record PlanSummaryResponse(
    string Id, string Title, string Goal, WorkPlanStatus Status, long Version, PlanPausedReason? PausedReason, string? StatusReason,
    string OwnerUserId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    decimal SpentUsd, decimal EstimatedUsd, decimal MaxPlanCostUsd, int TaskCount, int DoneCount, IReadOnlyList<string> AttentionTasks, string? BrandId = null);

/// <summary>A page of plans, newest first.</summary>
public sealed record PlanListResponse(IReadOnlyList<PlanSummaryResponse> Items, int Page, int PageSize, int Total, bool HasMore);

/// <summary>Who does a task, with the name a person reads (<c>null</c> when the agent is gone).</summary>
public sealed record PlanAssigneeResponse(PlanAssigneeKind Kind, Guid? AgentId, string? Role, string? Name);

/// <summary>A task of the plan.</summary>
public sealed record PlanTaskResponse(
    string Id, string Title, string Instructions, IReadOnlyList<string> DependsOn, PlanTaskStatus Status, PlanAssigneeResponse Assignee,
    IReadOnlyList<string>? WriteTools, IReadOnlyList<DoneCheck> DoneWhen, decimal EstimatedUsd, string? ModelOverride, ReasoningEffort? Effort,
    string? ExclusiveResource, PlanTaskOutputs? Outputs, IReadOnlyList<PlanTaskNote> Notes, IReadOnlyList<TaskAttempt> Attempts,
    IReadOnlyList<PlanTaskEffect> EffectsDone, string? ParentTaskId, string? SkippedReason, PlanManualCompletion? ManualCompletion,
    bool NeedsHumanCheck, bool CanVerify);

/// <summary>A whole plan.</summary>
public sealed record PlanDetailResponse(
    PlanSummaryResponse Plan, PlanLimits Limits, PlanApprovalMode ApprovalMode, string? ApprovedBy, DateTimeOffset? ApprovedAt,
    AgentOutcome? Outcome, IReadOnlyList<PlanTaskResponse> Tasks, int ReplanCount, IReadOnlyList<PlanProblem> Problems,
    string? FinalReport, string? SessionId, bool CanManage, bool CanApprove);

/// <summary>A line of the journal.</summary>
public sealed record PlanEventResponse(long Sequence, PlanEventKind Kind, DateTimeOffset At, string Summary, string? TaskId, string? Actor, string? DataJson);

/// <summary>The plan settings of the organization.</summary>
public sealed record PlanSettingsResponse(PlanLimits Defaults, PlanApprovalMode ApprovalMode, long Version, PlanLimits Ceiling);

/// <summary>Body of <c>PUT api/lari/settings/plans</c>: the whole limits, with the version that was read.</summary>
public sealed record SavePlanSettingsRequest(PlanLimits Defaults, PlanApprovalMode ApprovalMode, long Version);
