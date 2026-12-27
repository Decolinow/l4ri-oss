using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Scheduling;

/// <summary>A run the scheduler wants started. Its id is already stored on the plan.</summary>
/// <param name="Plan">The plan.</param>
/// <param name="Task">The task.</param>
/// <param name="RunId">The run id to use.</param>
/// <param name="Input">The briefing, or the follow-up of a continued run.</param>
public sealed record PlanRunStart(WorkPlan Plan, PlanTask Task, Guid RunId, string Input)
{
    /// <summary>The finished run whose transcript this one carries on; <c>null</c> for a fresh run.</summary>
    public Guid? ContinuesRunId { get; init; }
    /// <summary>Carry the continued run on only up to this event sequence.</summary>
    public long? ContinuesFromSequence { get; init; }
    /// <summary>The most this run may spend, in USD.</summary>
    public decimal MaxCostUsd { get; init; }
}

/// <summary>Where a run of a task stands.</summary>
public enum PlanRunState
{
    /// <summary>It is executing or about to.</summary>
    Running,
    /// <summary>It waits for an approval or an answer.</summary>
    Waiting,
    /// <summary>It ended with an answer.</summary>
    Completed,
    /// <summary>A limit stopped it.</summary>
    Capped,
    /// <summary>It failed.</summary>
    Failed,
    /// <summary>Somebody cancelled it.</summary>
    Cancelled,
    /// <summary>Its worker is gone, or it never started.</summary>
    Lost
}

/// <summary>What the scheduler reads about a run.</summary>
/// <param name="State">Where it stands.</param>
public sealed record PlanRunSnapshot(PlanRunState State)
{
    /// <summary>The last sign of progress; <c>null</c> when nothing is known.</summary>
    public DateTimeOffset? LastActivity { get; init; }
    /// <summary>What the run cost, in USD, as far as this process knows.</summary>
    public decimal CostUsd { get; init; }
    /// <summary>The final answer.</summary>
    public string? Output { get; init; }
    /// <summary>The limit that stopped a capped run.</summary>
    public string? CappedBy { get; init; }
    /// <summary>Why it failed.</summary>
    public string? Error { get; init; }
    /// <summary>Whether running it again may succeed (provider error, lost worker).</summary>
    public bool Retryable { get; init; }
    /// <summary>The wait the provider asked for before it is called again; <c>null</c> when it named none.</summary>
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>A spending budget of the tenant stopped it.</summary>
    public bool BudgetExceeded { get; init; }
    /// <summary>The writes the run executed.</summary>
    public IReadOnlyList<PlanTaskEffect> Effects { get; init; } = [];
}

/// <summary>Starts, reads and stops the runs of plan tasks.</summary>
public interface IPlanRunExecutor
{
    /// <summary>Starts the run and returns without waiting for it; <c>false</c> when the assignee cannot be used.</summary>
    ValueTask<bool> StartAsync(PlanRunStart start, CancellationToken cancellationToken = default);

    /// <summary>Reads a run of a task.</summary>
    ValueTask<PlanRunSnapshot> ObserveAsync(WorkPlan plan, PlanTask task, Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Whether a new run can carry on <paramref name="previousRunId"/> with room to spare in the context window.</summary>
    ValueTask<bool> CanContinueAsync(WorkPlan plan, PlanTask task, Guid previousRunId, CancellationToken cancellationToken = default);

    /// <summary>Stops a run; a finished one is left alone.</summary>
    ValueTask CancelAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default);
}
