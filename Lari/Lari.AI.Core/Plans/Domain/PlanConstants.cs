namespace Lari.AI.Core.Plans.Domain;

/// <summary>Labels that tie a run to a plan in telemetry and traces.</summary>
public static class PlanRunLabels
{
    /// <summary>The plan id.</summary>
    public const string PlanId = "lari.plan.id";
    /// <summary>The task id inside the plan.</summary>
    public const string TaskId = "lari.plan.task";
    /// <summary>The attempt number of the task.</summary>
    public const string Attempt = "lari.plan.attempt";
}

/// <summary>Well-known values and size limits of plans.</summary>
public static class PlanConstants
{
    /// <summary>
    /// The request item (<c>HttpContext.Items</c>) in which a host leaves the brand it has checked the caller may use, so a plan
    /// created by that request is pinned to it. Only the server writes it.
    /// </summary>
    public const string BrandPinItem = "Lari.BrandPin";

    /// <summary>The exclusive resource of tasks that use the GPU: one at a time in a tenant.</summary>
    public const string GpuResource = "gpu";
    /// <summary>The built-in default planner model.</summary>
    public const string DefaultPlannerModel = "claude-opus-5-5";
    /// <summary>The most tasks any plan may hold, whatever its limits say (skipped ones included).</summary>
    public const int MaxTasks = 100;
    /// <summary>The longest task id.</summary>
    public const int MaxTaskIdLength = 32;
    /// <summary>The longest task output summary.</summary>
    public const int MaxSummaryLength = 4000;
    /// <summary>The most progress notes of a task.</summary>
    public const int MaxNotes = 50;
    /// <summary>The longest progress note.</summary>
    public const int MaxNoteLength = 500;
    /// <summary>The deepest chain of split tasks.</summary>
    public const int MaxSplitDepth = 2;
    /// <summary>The most events a store returns in one read.</summary>
    public const int MaxEventPage = 1000;
}
