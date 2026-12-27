namespace Lari.AI.Core.Plans.Domain;

/// <summary>The limits of one plan. The initial values are the defaults; <see cref="Validate"/> checks the accepted ranges.</summary>
public sealed record PlanLimits
{
    /// <summary>Most the plan may spend, in USD (1 to 200). Reaching it pauses the plan.</summary>
    public decimal MaxPlanCostUsd { get; init; } = 20m;
    /// <summary>Longest time a plan may run (10 minutes to 7 days). Reaching it pauses the plan.</summary>
    public TimeSpan MaxPlanDuration { get; init; } = TimeSpan.FromHours(24);
    /// <summary>Most tasks of a plan (1 to 100).</summary>
    public int MaxTasks { get; init; } = 30;
    /// <summary>Most tasks that run at the same time (1 to 10).</summary>
    public int MaxParallelTasks { get; init; } = 3;
    /// <summary>Attempts of a task before it fails (1 to 5).</summary>
    public int MaxAttemptsPerTask { get; init; } = 3;
    /// <summary>Continuations of a run stopped at a limit inside one attempt (0 to 5).</summary>
    public int MaxContinuationsPerAttempt { get; init; } = 2;
    /// <summary>Retries after provider errors or a lost worker that do not use an attempt (0 to 10).</summary>
    public int MaxInfraRetries { get; init; } = 5;
    /// <summary>Times a plan may be changed by the planner (0 to 10).</summary>
    public int MaxReplans { get; init; } = 3;
    /// <summary>A running task with no event for this long is cancelled and retried (5 minutes to 6 hours).</summary>
    public TimeSpan TaskStallTimeout { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>A question unanswered for this long causes a replan (1 hour to 7 days).</summary>
    public TimeSpan QuestionTimeout { get; init; } = TimeSpan.FromHours(24);
    /// <summary>The model of the planner.</summary>
    public string PlannerModel { get; init; } = PlanConstants.DefaultPlannerModel;
    /// <summary>
    /// The model of the reviewer. <c>null</c> uses the model of the task's assignee agent, or <see cref="PlannerModel"/> when there
    /// is none (a person, or an agent without a model of its own here).
    /// </summary>
    public string? VerifierModel { get; init; }
    /// <summary>Under <see cref="PlanApprovalMode.WhenRisky"/>, a plan estimated at most at this starts without approval (0 to 50).</summary>
    public decimal AutoApproveUnderUsd { get; init; } = 2m;
    /// <summary>
    /// A stronger model the assignees may consult in the middle of a task, through the provider's advisor tool; <c>null</c>, the
    /// default, offers none. An assignee whose model or provider cannot consult it runs as without it.
    /// </summary>
    public string? AdvisorModel { get; init; }
    /// <summary>Most consultations of <see cref="AdvisorModel"/> over all runs of one task (1 to 10).</summary>
    public int AdvisorMaxUsesPerTask { get; init; } = 3;

    /// <summary>The largest accepted values; the default ceiling of an installation.</summary>
    public static PlanLimits Maximum { get; } = new()
    {
        MaxPlanCostUsd = 200m,
        MaxPlanDuration = TimeSpan.FromDays(7),
        MaxTasks = PlanConstants.MaxTasks,
        MaxParallelTasks = 10,
        MaxAttemptsPerTask = 5,
        MaxContinuationsPerAttempt = 5,
        MaxInfraRetries = 10,
        MaxReplans = 10,
        TaskStallTimeout = TimeSpan.FromHours(6),
        QuestionTimeout = TimeSpan.FromDays(7),
        AutoApproveUnderUsd = 50m,
        AdvisorMaxUsesPerTask = 10
    };

    /// <summary>The first value out of range, or <c>null</c> when every value is accepted.</summary>
    public string? Validate() => Problems().FirstOrDefault();

    /// <summary>Every value out of range; empty when all are accepted. Each sentence starts with the name of the field.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (MaxPlanCostUsd is < 1 or > 200) problems.Add("MaxPlanCostUsd must be between 1 and 200.");
        if (MaxPlanDuration < TimeSpan.FromMinutes(10) || MaxPlanDuration > TimeSpan.FromDays(7)) problems.Add("MaxPlanDuration must be between 10 minutes and 7 days.");
        if (MaxTasks is < 1 or > PlanConstants.MaxTasks) problems.Add("MaxTasks must be between 1 and 100.");
        if (MaxParallelTasks is < 1 or > 10) problems.Add("MaxParallelTasks must be between 1 and 10.");
        if (MaxAttemptsPerTask is < 1 or > 5) problems.Add("MaxAttemptsPerTask must be between 1 and 5.");
        if (MaxContinuationsPerAttempt is < 0 or > 5) problems.Add("MaxContinuationsPerAttempt must be between 0 and 5.");
        if (MaxInfraRetries is < 0 or > 10) problems.Add("MaxInfraRetries must be between 0 and 10.");
        if (MaxReplans is < 0 or > 10) problems.Add("MaxReplans must be between 0 and 10.");
        if (TaskStallTimeout < TimeSpan.FromMinutes(5) || TaskStallTimeout > TimeSpan.FromHours(6)) problems.Add("TaskStallTimeout must be between 5 minutes and 6 hours.");
        if (QuestionTimeout < TimeSpan.FromHours(1) || QuestionTimeout > TimeSpan.FromDays(7)) problems.Add("QuestionTimeout must be between 1 hour and 7 days.");
        if (string.IsNullOrWhiteSpace(PlannerModel)) problems.Add("PlannerModel is required.");
        if (AdvisorMaxUsesPerTask is < 1 or > 10) problems.Add("AdvisorMaxUsesPerTask must be between 1 and 10.");
        if (AutoApproveUnderUsd is < 0 or > 50) problems.Add("AutoApproveUnderUsd must be between 0 and 50.");
        return problems;
    }

    /// <summary>These limits with every number lowered to the one of <paramref name="ceiling"/> when that is smaller. Models are kept.</summary>
    public PlanLimits CappedBy(PlanLimits ceiling)
    {
        ArgumentNullException.ThrowIfNull(ceiling);
        return this with
        {
            MaxPlanCostUsd = Math.Min(MaxPlanCostUsd, ceiling.MaxPlanCostUsd),
            MaxPlanDuration = Min(MaxPlanDuration, ceiling.MaxPlanDuration),
            MaxTasks = Math.Min(MaxTasks, ceiling.MaxTasks),
            MaxParallelTasks = Math.Min(MaxParallelTasks, ceiling.MaxParallelTasks),
            MaxAttemptsPerTask = Math.Min(MaxAttemptsPerTask, ceiling.MaxAttemptsPerTask),
            MaxContinuationsPerAttempt = Math.Min(MaxContinuationsPerAttempt, ceiling.MaxContinuationsPerAttempt),
            MaxInfraRetries = Math.Min(MaxInfraRetries, ceiling.MaxInfraRetries),
            MaxReplans = Math.Min(MaxReplans, ceiling.MaxReplans),
            TaskStallTimeout = Min(TaskStallTimeout, ceiling.TaskStallTimeout),
            QuestionTimeout = Min(QuestionTimeout, ceiling.QuestionTimeout),
            AutoApproveUnderUsd = Math.Min(AutoApproveUnderUsd, ceiling.AutoApproveUnderUsd),
            AdvisorMaxUsesPerTask = Math.Min(AdvisorMaxUsesPerTask, ceiling.AdvisorMaxUsesPerTask)
        };
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

/// <summary>Installation settings of plans.</summary>
public sealed class PlanOptions
{
    /// <summary>The limits of a tenant that saved none.</summary>
    public PlanLimits Defaults { get; set; } = new();
    /// <summary>The most any tenant or plan may set.</summary>
    public PlanLimits Ceiling { get; set; } = PlanLimits.Maximum;
    /// <summary>The approval mode of a tenant that saved none.</summary>
    public PlanApprovalMode ApprovalMode { get; set; } = PlanApprovalMode.WhenRisky;
}

/// <summary>The plan settings of a tenant.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="Defaults">The limits of new plans.</param>
/// <param name="ApprovalMode">When new plans wait for approval.</param>
/// <param name="Version">Optimistic concurrency token; 0 before the first save.</param>
public sealed record PlanSettings(string TenantId, PlanLimits Defaults, PlanApprovalMode ApprovalMode, long Version = 0)
{
    /// <summary>What applies to a tenant: its saved settings, or the installation's, never above the ceiling.</summary>
    public static PlanSettings Effective(string tenantId, PlanSettings? saved, PlanOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = saved ?? new PlanSettings(tenantId, options.Defaults, options.ApprovalMode);
        return settings with { Defaults = settings.Defaults.CappedBy(options.Ceiling) };
    }
}

/// <summary>The rule that says whether a plan waits for a person.</summary>
public static class PlanApprovalPolicy
{
    /// <summary>Whether the plan needs approval before it starts.</summary>
    public static bool RequiresApproval(PlanApprovalMode mode, bool usesWriteTools, bool hasHumanAssignee, decimal estimatedUsd, decimal autoApproveUnderUsd)
        => mode switch
        {
            PlanApprovalMode.Never => false,
            PlanApprovalMode.WhenRisky => usesWriteTools || hasHumanAssignee || estimatedUsd > autoApproveUnderUsd,
            _ => true
        };
}
