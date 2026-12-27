namespace Lari.AI.Core.Plans.Domain;

/// <summary>The state of a work plan. It changes only through the methods of <see cref="WorkPlan"/>.</summary>
public enum WorkPlanStatus
{
    /// <summary>The planner is still writing the tasks.</summary>
    Drafting,
    /// <summary>A draft that is not submitted: rejected, or with validation problems.</summary>
    Draft,
    /// <summary>Waiting for one approval of the whole plan.</summary>
    AwaitingApproval,
    /// <summary>Tasks are released and run.</summary>
    Running,
    /// <summary>Stopped for a reason (<see cref="PlanPausedReason"/>); it can resume.</summary>
    Paused,
    /// <summary>Every task is done or skipped and the outcome of the whole plan is being checked.</summary>
    Verifying,
    /// <summary>Finished and checked. Final.</summary>
    Completed,
    /// <summary>Gave up. Final.</summary>
    Failed,
    /// <summary>Cancelled by a person. Final.</summary>
    Cancelled
}

/// <summary>Why a plan is paused.</summary>
public enum PlanPausedReason
{
    /// <summary>A person paused it.</summary>
    User,
    /// <summary>The cost limit of the plan was reached.</summary>
    Budget,
    /// <summary>The duration limit of the plan was reached.</summary>
    Duration,
    /// <summary>A person has to decide something.</summary>
    NeedsInput,
    /// <summary>The plan was changed as many times as allowed.</summary>
    ReplansExhausted
}

/// <summary>When a plan waits for a person before it starts.</summary>
public enum PlanApprovalMode
{
    /// <summary>Every plan is approved by a person.</summary>
    Always,
    /// <summary>Only a plan with write tools, a human assignee or an estimated cost above <see cref="PlanLimits.AutoApproveUnderUsd"/>.</summary>
    WhenRisky,
    /// <summary>No approval. Only an administrator sets this.</summary>
    Never
}

/// <summary>The state of one task of a plan. It changes only through the methods of <see cref="PlanTask"/>.</summary>
public enum PlanTaskStatus
{
    /// <summary>Waiting for its dependencies.</summary>
    Pending,
    /// <summary>Every dependency is done or skipped; it can start.</summary>
    Ready,
    /// <summary>A run works on it.</summary>
    Running,
    /// <summary>Its run waits for an approval or for an answer.</summary>
    WaitingForInput,
    /// <summary>Reported; being checked by someone who did not do it.</summary>
    Verifying,
    /// <summary>Checked, or completed by hand.</summary>
    Done,
    /// <summary>Used up its attempts, or cannot be done as written.</summary>
    Failed,
    /// <summary>A dependency failed or was cancelled.</summary>
    Blocked,
    /// <summary>Left out on purpose; dependents go on. Final.</summary>
    Skipped,
    /// <summary>Cancelled. Final.</summary>
    Cancelled
}

/// <summary>The legal status moves of plans and tasks.</summary>
public static class PlanTransitions
{
    /// <summary>Whether a plan may move from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanTransition(WorkPlanStatus from, WorkPlanStatus to)
        => from switch
        {
            WorkPlanStatus.Drafting => to is WorkPlanStatus.Draft or WorkPlanStatus.AwaitingApproval or WorkPlanStatus.Running
                or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            WorkPlanStatus.Draft => to is WorkPlanStatus.Drafting or WorkPlanStatus.AwaitingApproval or WorkPlanStatus.Running
                or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            WorkPlanStatus.AwaitingApproval => to is WorkPlanStatus.Running or WorkPlanStatus.Draft
                or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            WorkPlanStatus.Running => to is WorkPlanStatus.Paused or WorkPlanStatus.Verifying or WorkPlanStatus.AwaitingApproval
                or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            WorkPlanStatus.Paused => to is WorkPlanStatus.Running or WorkPlanStatus.Verifying or WorkPlanStatus.AwaitingApproval
                or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            WorkPlanStatus.Verifying => to is WorkPlanStatus.Completed or WorkPlanStatus.Running or WorkPlanStatus.Paused
                or WorkPlanStatus.AwaitingApproval or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled,
            _ => false
        };

    /// <summary>Whether a task may move from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static bool CanTransition(PlanTaskStatus from, PlanTaskStatus to)
        => from switch
        {
            PlanTaskStatus.Pending => to is PlanTaskStatus.Ready or PlanTaskStatus.Blocked or PlanTaskStatus.Skipped
                or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            PlanTaskStatus.Ready => to is PlanTaskStatus.Pending or PlanTaskStatus.Running or PlanTaskStatus.Blocked
                or PlanTaskStatus.Skipped or PlanTaskStatus.Failed or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            PlanTaskStatus.Running => to is PlanTaskStatus.WaitingForInput or PlanTaskStatus.Verifying or PlanTaskStatus.Ready
                or PlanTaskStatus.Pending or PlanTaskStatus.Failed or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            PlanTaskStatus.WaitingForInput => to is PlanTaskStatus.Running or PlanTaskStatus.Verifying or PlanTaskStatus.Ready
                or PlanTaskStatus.Pending or PlanTaskStatus.Failed or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            PlanTaskStatus.Verifying => to is PlanTaskStatus.Done or PlanTaskStatus.Ready or PlanTaskStatus.Running
                or PlanTaskStatus.Pending or PlanTaskStatus.Failed or PlanTaskStatus.Cancelled,
            PlanTaskStatus.Done => to is PlanTaskStatus.Pending,
            PlanTaskStatus.Failed => to is PlanTaskStatus.Pending or PlanTaskStatus.Skipped or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            PlanTaskStatus.Blocked => to is PlanTaskStatus.Pending or PlanTaskStatus.Skipped or PlanTaskStatus.Cancelled or PlanTaskStatus.Done,
            _ => false
        };

    /// <summary>Whether the plan status is final.</summary>
    public static bool IsTerminal(WorkPlanStatus status)
        => status is WorkPlanStatus.Completed or WorkPlanStatus.Failed or WorkPlanStatus.Cancelled;

    /// <summary>Whether a task counts as finished for its dependents (done or skipped).</summary>
    public static bool IsSettled(PlanTaskStatus status) => status is PlanTaskStatus.Done or PlanTaskStatus.Skipped;

    /// <summary>Whether a run of the task may be going on (running, waiting or being checked).</summary>
    public static bool IsActive(PlanTaskStatus status)
        => status is PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput or PlanTaskStatus.Verifying;

    /// <summary>Whether a replan or an edit may change the task: nothing of it is running or finished.</summary>
    public static bool IsEditable(PlanTaskStatus status)
        => status is PlanTaskStatus.Pending or PlanTaskStatus.Ready or PlanTaskStatus.Blocked or PlanTaskStatus.Failed;
}

/// <summary>A change a plan or a task does not allow.</summary>
public sealed class PlanRuleException(string code, string message) : InvalidOperationException(message)
{
    /// <summary>A stable machine code, for example <c>invalid_transition</c>.</summary>
    public string Code { get; } = code;

    /// <summary>The exception for an illegal status move.</summary>
    public static PlanRuleException Transition(string what, object from, object to)
        => new("invalid_transition", $"{what} cannot move from {from} to {to}.");
}
