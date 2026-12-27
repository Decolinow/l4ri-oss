namespace Lari.AI.Core.Plans.Domain;

/// <summary>The result of a check.</summary>
public enum PlanVerdict
{
    /// <summary>Every criterion passed.</summary>
    Satisfied,
    /// <summary>Not good enough; the reasons go back to the assignee.</summary>
    NeedsRevision,
    /// <summary>The criterion cannot apply to the task as written.</summary>
    Failed,
    /// <summary>Needs revision and no attempt is left.</summary>
    MaxAttemptsReached,
    /// <summary>The check did not finish; try it again.</summary>
    Interrupted,
    /// <summary>A person has to check it: a human criterion, or a reviewer that keeps failing.</summary>
    NeedsHuman
}

/// <summary>Why an attempt ended.</summary>
public enum TaskAttemptEndReason
{
    /// <summary>The check passed.</summary>
    Verified,
    /// <summary>The check asked for changes.</summary>
    NeedsRevision,
    /// <summary>The run or the check failed.</summary>
    Error,
    /// <summary>The worker was lost.</summary>
    WorkerLost,
    /// <summary>A person stopped it.</summary>
    CancelledByUser,
    /// <summary>No progress within the stall timeout.</summary>
    Stalled
}

/// <summary>The outcome of one criterion.</summary>
/// <param name="Criterion">The criterion.</param>
/// <param name="Passed">Whether it passed.</param>
/// <param name="Reason">Why.</param>
/// <param name="Score">From 1 to 10 for a rubric criterion.</param>
public sealed record CriterionVerdict(string Criterion, bool Passed, string Reason, int? Score = null);

/// <summary>What a person decided on a human criterion.</summary>
/// <param name="Approved">Whether the person accepted the output.</param>
/// <param name="Reason">Why.</param>
/// <param name="By">The user id.</param>
/// <param name="At">When.</param>
public sealed record HumanDecision(bool Approved, string Reason, string By, DateTimeOffset At);

/// <summary>One attempt at a task. It is open while <see cref="FinishedAt"/> is null.</summary>
/// <param name="Number">1 for the first attempt.</param>
/// <param name="StartedAt">When it started.</param>
public sealed record TaskAttempt(int Number, DateTimeOffset StartedAt)
{
    /// <summary>The run of the attempt and the runs that continued or repeated it.</summary>
    public IReadOnlyList<Guid> RunIds { get; init; } = [];
    /// <summary>When it ended.</summary>
    public DateTimeOffset? FinishedAt { get; init; }
    /// <summary>What it cost, in USD, reviews included.</summary>
    public decimal CostUsd { get; init; }
    /// <summary>The limit that stopped a run, when one did.</summary>
    public string? CappedBy { get; init; }
    /// <summary>The verdict of the last check.</summary>
    public PlanVerdict? Verdict { get; init; }
    /// <summary>The outcome of each criterion.</summary>
    public IReadOnlyList<CriterionVerdict> VerdictReasons { get; init; } = [];
    /// <summary>The decision of a person on a human criterion.</summary>
    public HumanDecision? HumanDecision { get; init; }
    /// <summary>Continuations of a capped run.</summary>
    public int Continuations { get; init; }
    /// <summary>Retries that did not use an attempt.</summary>
    public int InfraRetries { get; init; }
    /// <summary>Why it ended.</summary>
    public TaskAttemptEndReason? EndReason { get; init; }

    /// <summary>Whether the attempt has not ended.</summary>
    public bool IsOpen => FinishedAt is null;
}
