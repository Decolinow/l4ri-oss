using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Plans.Domain;

/// <summary>Who does a task.</summary>
public enum PlanAssigneeKind
{
    /// <summary>A given agent.</summary>
    Agent,
    /// <summary>The agent that asked for the plan.</summary>
    Self,
    /// <summary>A person with a role.</summary>
    Human
}

/// <summary>The assignee of a task.</summary>
/// <param name="Kind">Who.</param>
/// <param name="AgentId">The agent, for <see cref="PlanAssigneeKind.Agent"/>.</param>
/// <param name="Role">The role, for <see cref="PlanAssigneeKind.Human"/>.</param>
public sealed record PlanAssignee(PlanAssigneeKind Kind, Guid? AgentId = null, string? Role = null)
{
    /// <summary>A given agent.</summary>
    public static PlanAssignee Agent(Guid agentId) => new(PlanAssigneeKind.Agent, agentId);
    /// <summary>The agent that asked for the plan.</summary>
    public static PlanAssignee Self { get; } = new(PlanAssigneeKind.Self);
    /// <summary>A person with a role.</summary>
    public static PlanAssignee Human(string role) => new(PlanAssigneeKind.Human, Role: role);
}

/// <summary>A delivered artifact.</summary>
/// <param name="Kind">File, media or record.</param>
/// <param name="Id">Its id in its own store.</param>
/// <param name="Name">A name a person can read.</param>
/// <param name="MediaType">The media type, when known.</param>
public sealed record PlanArtifactRef(PlanArtifactKind Kind, string Id, string? Name = null, string? MediaType = null);

/// <summary>What a task delivered.</summary>
/// <param name="Summary">At most <see cref="PlanConstants.MaxSummaryLength"/> characters.</param>
public sealed record PlanTaskOutputs(string Summary)
{
    /// <summary>The artifacts.</summary>
    public IReadOnlyList<PlanArtifactRef> Artifacts { get; init; } = [];
}

/// <summary>A durable progress note.</summary>
/// <param name="At">When.</param>
/// <param name="Text">At most <see cref="PlanConstants.MaxNoteLength"/> characters.</param>
public sealed record PlanTaskNote(DateTimeOffset At, string Text);

/// <summary>An approved write that was executed: a later attempt is told not to repeat it.</summary>
/// <param name="ToolName">The tool.</param>
/// <param name="Summary">What it did, safe to show.</param>
/// <param name="RunId">The run.</param>
/// <param name="At">When.</param>
public sealed record PlanTaskEffect(string ToolName, string Summary, Guid RunId, DateTimeOffset At);

/// <summary>Where a redo takes up an earlier run: what it did up to the step is kept.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Sequence">The event sequence of the step.</param>
public sealed record PlanForkPoint(Guid RunId, long Sequence);

/// <summary>A task marked done by a person.</summary>
/// <param name="By">The user id.</param>
/// <param name="Reason">Why.</param>
/// <param name="At">When.</param>
public sealed record PlanManualCompletion(string By, string Reason, DateTimeOffset At);

/// <summary>
/// One task of a <see cref="WorkPlan"/>. Immutable: the methods return the changed task and refuse an illegal move with
/// <see cref="PlanRuleException"/>.
/// </summary>
/// <param name="Id">Short and stable inside the plan, for example <c>t3</c>.</param>
/// <param name="Title">The name a person reads.</param>
/// <param name="Instructions">What to do.</param>
/// <param name="Assignee">Who does it.</param>
public sealed record PlanTask(string Id, string Title, string Instructions, PlanAssignee Assignee)
{
    /// <summary>Ids of the tasks that must be done or skipped first.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    /// <summary>The done criteria, at least one.</summary>
    public IReadOnlyList<DoneCheck> DoneWhen { get; init; } = [];
    /// <summary>A model among the ones the agent allows, instead of its own.</summary>
    public string? ModelOverride { get; init; }
    /// <summary>A reasoning effort instead of the agent's.</summary>
    public ReasoningEffort? Effort { get; init; }
    /// <summary>A resource only one task uses at a time, for example <see cref="PlanConstants.GpuResource"/>.</summary>
    public string? ExclusiveResource { get; init; }
    /// <summary>The planner's cost estimate, in USD.</summary>
    public decimal EstimatedUsd { get; init; }
    /// <summary>The part of the plan budget this task may spend; <c>null</c> leaves the rest of the plan.</summary>
    public decimal? CostShareUsd { get; init; }
    /// <summary>Attempts allowed instead of the plan's.</summary>
    public int? MaxAttempts { get; init; }
    /// <summary>The state.</summary>
    public PlanTaskStatus Status { get; init; }
    /// <summary>The attempts, oldest first.</summary>
    public IReadOnlyList<TaskAttempt> Attempts { get; init; } = [];
    /// <summary>Attempts that no longer count against the limit (the task was changed or redone).</summary>
    public int AttemptOffset { get; init; }
    /// <summary>Set by a redo from a step; the next run clears it.</summary>
    public PlanForkPoint? ForkFrom { get; init; }
    /// <summary>A retry may not start before this time.</summary>
    public DateTimeOffset? NotBefore { get; init; }
    /// <summary>What it delivered.</summary>
    public PlanTaskOutputs? Outputs { get; init; }
    /// <summary>Progress notes, append-only.</summary>
    public IReadOnlyList<PlanTaskNote> Notes { get; init; } = [];
    /// <summary>Writes already executed.</summary>
    public IReadOnlyList<PlanTaskEffect> EffectsDone { get; init; } = [];
    /// <summary>The task this one was split from.</summary>
    public string? ParentTaskId { get; init; }
    /// <summary>Why it was skipped.</summary>
    public string? SkippedReason { get; init; }
    /// <summary>Set when a person marked it done.</summary>
    public PlanManualCompletion? ManualCompletion { get; init; }

    /// <summary>The last attempt, when it has not ended.</summary>
    public TaskAttempt? OpenAttempt => Attempts.Count > 0 && Attempts[^1].IsOpen ? Attempts[^1] : null;

    /// <summary>Attempts that count against the limit.</summary>
    public int AttemptsSpent => Attempts.Count - AttemptOffset;

    private PlanTask MoveTo(PlanTaskStatus to)
        => PlanTransitions.CanTransition(Status, to)
            ? this with { Status = to }
            : throw PlanRuleException.Transition($"Task {Id}", Status, to);

    private void Require(PlanTaskStatus to, params PlanTaskStatus[] from)
    {
        if (!from.Contains(Status)) throw PlanRuleException.Transition($"Task {Id}", Status, to);
    }

    private PlanTask WithOpenAttempt(Func<TaskAttempt, TaskAttempt> change)
    {
        var open = OpenAttempt ?? throw new PlanRuleException("no_open_attempt", $"Task {Id} has no open attempt.");
        return this with { Attempts = [.. Attempts.Take(Attempts.Count - 1), change(open)] };
    }

    private PlanTask CloseAttempt(TaskAttemptEndReason reason, DateTimeOffset now)
        => OpenAttempt is null ? this : WithOpenAttempt(a => a with { FinishedAt = now, EndReason = reason });

    /// <summary>Pending to ready.</summary>
    public PlanTask MakeReady()
    {
        Require(PlanTaskStatus.Ready, PlanTaskStatus.Pending);
        return MoveTo(PlanTaskStatus.Ready);
    }

    /// <summary>Ready back to pending, when a dependency was added or redone.</summary>
    public PlanTask ReturnToPending()
    {
        Require(PlanTaskStatus.Pending, PlanTaskStatus.Ready);
        return MoveTo(PlanTaskStatus.Pending);
    }

    /// <summary>A dependency failed or was cancelled.</summary>
    public PlanTask Block() => MoveTo(PlanTaskStatus.Blocked);

    /// <summary>The dependency problem is gone.</summary>
    public PlanTask Unblock()
    {
        Require(PlanTaskStatus.Pending, PlanTaskStatus.Blocked);
        return MoveTo(PlanTaskStatus.Pending);
    }

    /// <summary>
    /// Ready to running with a new run. It resumes the open attempt (after <see cref="Defer"/> or <see cref="Interrupt"/>) or opens the
    /// next one. Store the plan with the run id before the run starts, so the tools of the run find the task.
    /// </summary>
    public PlanTask StartRun(Guid runId, DateTimeOffset now)
    {
        Require(PlanTaskStatus.Running, PlanTaskStatus.Ready);
        var moved = MoveTo(PlanTaskStatus.Running) with { NotBefore = null, ForkFrom = null };
        return moved.OpenAttempt is null
            ? moved with { Attempts = [.. moved.Attempts, new TaskAttempt(moved.Attempts.Count + 1, now) { RunIds = [runId] }] }
            : moved.WithOpenAttempt(a => a with { RunIds = [.. a.RunIds, runId] });
    }

    /// <summary>A run stopped at a limit is continued inside the same attempt.</summary>
    public PlanTask Continue(Guid runId, string? cappedBy)
    {
        Require(PlanTaskStatus.Running, PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput);
        return (this with { Status = PlanTaskStatus.Running })
            .WithOpenAttempt(a => a with { RunIds = [.. a.RunIds, runId], CappedBy = cappedBy, Continuations = a.Continuations + 1 });
    }

    /// <summary>A provider error or a lost worker: back to ready without using an attempt.</summary>
    public PlanTask Defer(DateTimeOffset notBefore)
    {
        Require(PlanTaskStatus.Ready, PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput);
        return (MoveTo(PlanTaskStatus.Ready) with { NotBefore = notBefore }).WithOpenAttempt(a => a with { InfraRetries = a.InfraRetries + 1 });
    }

    /// <summary>The plan was paused at once: back to ready, the attempt stays open and nothing is counted.</summary>
    public PlanTask Interrupt()
    {
        Require(PlanTaskStatus.Ready, PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput, PlanTaskStatus.Verifying);
        return MoveTo(PlanTaskStatus.Ready);
    }

    /// <summary>The run waits for an approval or an answer.</summary>
    public PlanTask WaitForInput()
    {
        Require(PlanTaskStatus.WaitingForInput, PlanTaskStatus.Running);
        return MoveTo(PlanTaskStatus.WaitingForInput);
    }

    /// <summary>The awaited approval or answer arrived.</summary>
    public PlanTask ResumeFromInput()
    {
        Require(PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput);
        return MoveTo(PlanTaskStatus.Running);
    }

    /// <summary>Stores the report of the assignee; the status changes when the run ends (<see cref="BeginVerification"/>).</summary>
    public PlanTask Report(PlanTaskOutputs outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        Require(PlanTaskStatus.Verifying, PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput);
        if (outputs.Summary.Length > PlanConstants.MaxSummaryLength)
        {
            throw new PlanRuleException("summary_too_long", $"The summary is limited to {PlanConstants.MaxSummaryLength} characters.");
        }

        return this with { Outputs = outputs };
    }

    /// <summary>The run ended; the output is checked.</summary>
    public PlanTask BeginVerification()
    {
        Require(PlanTaskStatus.Verifying, PlanTaskStatus.Running, PlanTaskStatus.WaitingForInput);
        return MoveTo(PlanTaskStatus.Verifying);
    }

    /// <summary>Adds cost to the open attempt.</summary>
    public PlanTask AddCost(decimal usd) => WithOpenAttempt(a => a with { CostUsd = a.CostUsd + usd });

    /// <summary>Records what a person decided on a human criterion; the check then runs again.</summary>
    public PlanTask RecordHumanDecision(HumanDecision decision)
    {
        Require(PlanTaskStatus.Verifying, PlanTaskStatus.Verifying);
        return WithOpenAttempt(a => a with { HumanDecision = decision });
    }

    /// <summary>
    /// Applies a verdict. Satisfied: done. Needs revision: ready for the next attempt, or failed when none is left. Failed: failed.
    /// Interrupted and needs-human: stays in verification.
    /// </summary>
    public PlanTask ApplyVerdict(PlanVerdict verdict, IReadOnlyList<CriterionVerdict> reasons, int planMaxAttempts, DateTimeOffset now)
    {
        Require(PlanTaskStatus.Done, PlanTaskStatus.Verifying);
        var exhausted = verdict == PlanVerdict.NeedsRevision && AttemptsSpent >= (MaxAttempts ?? planMaxAttempts);
        var recorded = exhausted ? PlanVerdict.MaxAttemptsReached : verdict;
        var task = WithOpenAttempt(a => a with { Verdict = recorded, VerdictReasons = reasons });
        return recorded switch
        {
            PlanVerdict.Satisfied => task.CloseAttempt(TaskAttemptEndReason.Verified, now).MoveTo(PlanTaskStatus.Done),
            PlanVerdict.NeedsRevision => task.CloseAttempt(TaskAttemptEndReason.NeedsRevision, now).MoveTo(PlanTaskStatus.Ready),
            PlanVerdict.MaxAttemptsReached => task.CloseAttempt(TaskAttemptEndReason.NeedsRevision, now).MoveTo(PlanTaskStatus.Failed),
            PlanVerdict.Failed => task.CloseAttempt(TaskAttemptEndReason.Error, now).MoveTo(PlanTaskStatus.Failed),
            _ => task
        };
    }

    /// <summary>The task failed for good (stall, retries used up, assignee gone).</summary>
    public PlanTask Fail(TaskAttemptEndReason reason, DateTimeOffset now) => CloseAttempt(reason, now).MoveTo(PlanTaskStatus.Failed);

    /// <summary>
    /// A person redoes the task: back to pending with a fresh attempt budget. Notes and executed writes are kept. A skipped or
    /// cancelled task cannot be redone.
    /// </summary>
    public PlanTask Retry(DateTimeOffset now)
    {
        var closed = CloseAttempt(TaskAttemptEndReason.CancelledByUser, now);
        var moved = closed.Status == PlanTaskStatus.Pending ? closed : closed.MoveTo(PlanTaskStatus.Pending);
        return moved with { AttemptOffset = moved.Attempts.Count, NotBefore = null, Outputs = null, ManualCompletion = null, ForkFrom = null };
    }

    /// <summary>Leaves the task out; its dependents go on.</summary>
    public PlanTask Skip(string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new PlanRuleException("reason_required", "Skipping a task needs a reason.");
        return CloseAttempt(TaskAttemptEndReason.CancelledByUser, now).MoveTo(PlanTaskStatus.Skipped) with { SkippedReason = reason };
    }

    /// <summary>Cancels the task.</summary>
    public PlanTask Cancel(DateTimeOffset now) => CloseAttempt(TaskAttemptEndReason.CancelledByUser, now).MoveTo(PlanTaskStatus.Cancelled);

    /// <summary>A person marks the task done.</summary>
    public PlanTask CompleteManually(string by, string reason, string? summary, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new PlanRuleException("reason_required", "Completing a task by hand needs a reason.");
        return CloseAttempt(TaskAttemptEndReason.CancelledByUser, now).MoveTo(PlanTaskStatus.Done) with
        {
            ManualCompletion = new PlanManualCompletion(by, reason, now),
            Outputs = summary is null ? Outputs : new PlanTaskOutputs(summary) { Artifacts = Outputs?.Artifacts ?? [] }
        };
    }

    /// <summary>Appends a progress note.</summary>
    public PlanTask AddNote(string text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > PlanConstants.MaxNoteLength)
        {
            throw new PlanRuleException("invalid_note", $"A note needs 1 to {PlanConstants.MaxNoteLength} characters.");
        }

        return Notes.Count >= PlanConstants.MaxNotes
            ? throw new PlanRuleException("note_limit", $"A task keeps at most {PlanConstants.MaxNotes} notes.")
            : this with { Notes = [.. Notes, new PlanTaskNote(now, text)] };
    }

    /// <summary>Records a write that was executed.</summary>
    public PlanTask AddEffect(PlanTaskEffect effect) => this with { EffectsDone = [.. EffectsDone, effect] };
}
