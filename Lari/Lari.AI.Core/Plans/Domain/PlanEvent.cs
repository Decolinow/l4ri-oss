namespace Lari.AI.Core.Plans.Domain;

/// <summary>What happened to a plan.</summary>
public enum PlanEventKind
{
    /// <summary>Created.</summary>
    Created,
    /// <summary>Validated, or found invalid.</summary>
    Validated,
    /// <summary>Approved.</summary>
    Approved,
    /// <summary>Rejected.</summary>
    Rejected,
    /// <summary>A task became ready.</summary>
    TaskReleased,
    /// <summary>A run of a task started.</summary>
    TaskStarted,
    /// <summary>The assignee reported.</summary>
    TaskReported,
    /// <summary>A task was checked.</summary>
    TaskVerified,
    /// <summary>A task is retried.</summary>
    TaskRetried,
    /// <summary>The planner changed the plan.</summary>
    Replanned,
    /// <summary>A person changed the plan.</summary>
    Edited,
    /// <summary>Paused.</summary>
    Paused,
    /// <summary>Resumed.</summary>
    Resumed,
    /// <summary>A limit was reached.</summary>
    LimitReached,
    /// <summary>Completed.</summary>
    Completed,
    /// <summary>Failed.</summary>
    Failed,
    /// <summary>Cancelled.</summary>
    Cancelled
}

/// <summary>One line of the append-only journal of a plan: the source of the timeline and of the audit.</summary>
/// <param name="TenantId">The tenant.</param>
/// <param name="PlanId">The plan.</param>
/// <param name="Kind">What happened.</param>
/// <param name="At">When.</param>
/// <param name="Summary">One sentence, safe to show.</param>
public sealed record PlanEvent(string TenantId, string PlanId, PlanEventKind Kind, DateTimeOffset At, string Summary)
{
    /// <summary>Grows from 1 per plan; set by the store.</summary>
    public long Sequence { get; init; }
    /// <summary>The task it is about.</summary>
    public string? TaskId { get; init; }
    /// <summary>The user who did it; <c>null</c> for the system.</summary>
    public string? Actor { get; init; }
    /// <summary>Details as JSON, for example the difference made by a replan.</summary>
    public string? DataJson { get; init; }
}
