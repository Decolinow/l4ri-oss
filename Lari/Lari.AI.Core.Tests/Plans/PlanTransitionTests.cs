using Lari.AI.Core.Plans.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Plans;

public sealed class PlanTransitionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    // Each row lists every legal target of one status; every other pair must be refused.
    private static readonly Dictionary<WorkPlanStatus, WorkPlanStatus[]> PlanTable = new()
    {
        [WorkPlanStatus.Drafting] = [WorkPlanStatus.Draft, WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Running, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.Draft] = [WorkPlanStatus.Drafting, WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Running, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.AwaitingApproval] = [WorkPlanStatus.Running, WorkPlanStatus.Draft, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.Running] = [WorkPlanStatus.Paused, WorkPlanStatus.Verifying, WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.Paused] = [WorkPlanStatus.Running, WorkPlanStatus.Verifying, WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.Verifying] = [WorkPlanStatus.Completed, WorkPlanStatus.Running, WorkPlanStatus.Paused, WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Failed, WorkPlanStatus.Cancelled],
        [WorkPlanStatus.Completed] = [],
        [WorkPlanStatus.Failed] = [],
        [WorkPlanStatus.Cancelled] = []
    };

    private static readonly Dictionary<PlanTaskStatus, PlanTaskStatus[]> TaskTable = new()
    {
        [PlanTaskStatus.Pending] = [PlanTaskStatus.Ready, PlanTaskStatus.Blocked, PlanTaskStatus.Skipped, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.Ready] = [PlanTaskStatus.Pending, PlanTaskStatus.Running, PlanTaskStatus.Blocked, PlanTaskStatus.Skipped, PlanTaskStatus.Failed, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.Running] = [PlanTaskStatus.WaitingForInput, PlanTaskStatus.Verifying, PlanTaskStatus.Ready, PlanTaskStatus.Pending, PlanTaskStatus.Failed, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.WaitingForInput] = [PlanTaskStatus.Running, PlanTaskStatus.Verifying, PlanTaskStatus.Ready, PlanTaskStatus.Pending, PlanTaskStatus.Failed, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.Verifying] = [PlanTaskStatus.Done, PlanTaskStatus.Ready, PlanTaskStatus.Running, PlanTaskStatus.Pending, PlanTaskStatus.Failed, PlanTaskStatus.Cancelled],
        [PlanTaskStatus.Done] = [PlanTaskStatus.Pending],
        [PlanTaskStatus.Failed] = [PlanTaskStatus.Pending, PlanTaskStatus.Skipped, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.Blocked] = [PlanTaskStatus.Pending, PlanTaskStatus.Skipped, PlanTaskStatus.Cancelled, PlanTaskStatus.Done],
        [PlanTaskStatus.Skipped] = [],
        [PlanTaskStatus.Cancelled] = []
    };

    [Fact]
    public void PlanTransitionsMatchTheTable()
    {
        foreach (var from in Enum.GetValues<WorkPlanStatus>())
        {
            foreach (var to in Enum.GetValues<WorkPlanStatus>())
            {
                Assert.True(PlanTable[from].Contains(to) == PlanTransitions.CanTransition(from, to), $"{from} -> {to}");
            }
        }
    }

    [Fact]
    public void TaskTransitionsMatchTheTable()
    {
        foreach (var from in Enum.GetValues<PlanTaskStatus>())
        {
            foreach (var to in Enum.GetValues<PlanTaskStatus>())
            {
                Assert.True(TaskTable[from].Contains(to) == PlanTransitions.CanTransition(from, to), $"{from} -> {to}");
            }
        }
    }

    private static PlanTask Task(string id = "t1", params string[] dependsOn)
        => new(id, "Title " + id, "Do it", PlanAssignee.Agent(Guid.NewGuid()))
        {
            DependsOn = dependsOn,
            DoneWhen = [DoneCheck.Human("Looks right")]
        };

    private static WorkPlan Plan(params PlanTask[] tasks)
        => new(WorkPlan.NewId(), "tenant", "user", "Plan", "Goal", Guid.NewGuid(), T0) { Tasks = tasks };

    private static PlanTask Verifying(PlanTask task)
        => task.MakeReady().StartRun(Guid.NewGuid(), T0).BeginVerification();

    [Fact]
    public void ATaskReachesDoneOnlyThroughAVerdict()
    {
        var task = Verifying(Task());

        var done = task.ApplyVerdict(PlanVerdict.Satisfied, [], 3, T0);

        Assert.Equal(PlanTaskStatus.Done, done.Status);
        Assert.Equal(TaskAttemptEndReason.Verified, done.Attempts.Single().EndReason);
        Assert.Throws<PlanRuleException>(() => Task().MakeReady().ApplyVerdict(PlanVerdict.Satisfied, [], 3, T0));
    }

    [Fact]
    public void RevisionsUseAttemptsAndTheLastOneFails()
    {
        var first = Verifying(Task()).ApplyVerdict(PlanVerdict.NeedsRevision, [], 2, T0);
        var second = first.StartRun(Guid.NewGuid(), T0).BeginVerification().ApplyVerdict(PlanVerdict.NeedsRevision, [], 2, T0);

        Assert.Equal(PlanTaskStatus.Ready, first.Status);
        Assert.Equal(PlanTaskStatus.Failed, second.Status);
        Assert.Equal(PlanVerdict.MaxAttemptsReached, second.Attempts[^1].Verdict);
        Assert.Equal(2, second.AttemptsSpent);
    }

    [Fact]
    public void AnInfrastructureRetryAndAnImmediatePauseKeepTheAttempt()
    {
        var running = Task().MakeReady().StartRun(Guid.NewGuid(), T0);

        var again = running.Defer(T0.AddMinutes(1)).StartRun(Guid.NewGuid(), T0).Interrupt().StartRun(Guid.NewGuid(), T0);

        var attempt = Assert.Single(again.Attempts);
        Assert.Equal(3, attempt.RunIds.Count);
        Assert.Equal(1, attempt.InfraRetries);
        Assert.Null(again.NotBefore);
    }

    [Fact]
    public void RetryOfADoneTaskGivesAFreshAttemptBudget()
    {
        var done = Verifying(Task()).ApplyVerdict(PlanVerdict.Satisfied, [], 3, T0);

        var redone = done.Retry(T0);

        Assert.Equal(PlanTaskStatus.Pending, redone.Status);
        Assert.Equal(0, redone.AttemptsSpent);
        Assert.Single(redone.Attempts);
    }

    [Fact]
    public void SkippedAndCancelledTasksAreFinal()
    {
        Assert.Throws<PlanRuleException>(() => Task().Skip("not needed", T0).Retry(T0));
        Assert.Throws<PlanRuleException>(() => Task().Cancel(T0).MakeReady());
        Assert.Throws<PlanRuleException>(() => Task().Skip(" ", T0));
    }

    [Fact]
    public void NotesAreLimited()
    {
        var task = Task();
        for (var i = 0; i < PlanConstants.MaxNotes; i++) task = task.AddNote("n", T0);

        Assert.Equal("note_limit", Assert.Throws<PlanRuleException>(() => task.AddNote("n", T0)).Code);
        Assert.Throws<PlanRuleException>(() => Task().AddNote(new string('x', PlanConstants.MaxNoteLength + 1), T0));
    }

    [Fact]
    public void ReadinessFollowsDependencies()
    {
        var plan = Plan(Task("a"), Task("b", "a"), Task("c", "b")).RefreshReadiness();
        Assert.Equal([PlanTaskStatus.Ready, PlanTaskStatus.Pending, PlanTaskStatus.Pending], plan.Tasks.Select(t => t.Status));

        var failed = plan.WithTask(plan.Tasks[0].Fail(TaskAttemptEndReason.Error, T0), T0).RefreshReadiness();
        Assert.Equal([PlanTaskStatus.Failed, PlanTaskStatus.Blocked, PlanTaskStatus.Blocked], failed.Tasks.Select(t => t.Status));

        var skipped = failed.WithTask(failed.Tasks[0].Skip("not needed", T0), T0).RefreshReadiness();
        Assert.Equal([PlanTaskStatus.Skipped, PlanTaskStatus.Ready, PlanTaskStatus.Pending], skipped.Tasks.Select(t => t.Status));
    }

    [Fact]
    public void ApprovalNeedsTheVersionThatWasSeen()
    {
        var waiting = Plan(Task("a")) with { Version = 4 };
        waiting = waiting.Submit(requiresApproval: true, T0);

        Assert.Equal("version_conflict", Assert.Throws<PlanRuleException>(() => waiting.Approve("boss", 3, T0)).Code);

        var running = waiting.Approve("boss", 4, T0);
        Assert.Equal(WorkPlanStatus.Running, running.Status);
        Assert.Equal(4, running.ApprovedVersion);
        Assert.Equal(PlanTaskStatus.Ready, running.Tasks[0].Status);
    }

    [Fact]
    public void ARejectionReasonDoesNotFollowThePlanSentAgain()
    {
        var rejected = Plan(Task("a")).Submit(requiresApproval: true, T0).Reject("too costly", T0);
        Assert.Equal("too costly", rejected.StatusReason);

        Assert.Null(rejected.Submit(requiresApproval: true, T0).StatusReason);
    }

    [Fact]
    public void PauseNowAndCancelAskTheSchedulerToStopRuns()
    {
        var running = Plan(Task("a"), Task("b", "a")).Submit(requiresApproval: false, T0);
        running = running.WithTask(running.Tasks[0].StartRun(Guid.NewGuid(), T0), T0);

        Assert.False(running.Pause(PlanPausedReason.User, stopRunning: false, T0).StopRunningRequested);
        Assert.True(running.Pause(PlanPausedReason.User, stopRunning: true, T0).StopRunningRequested);

        var cancelled = running.Cancel("changed my mind", T0);
        Assert.True(cancelled.StopRunningRequested);
        Assert.True(cancelled.NeedsScheduling);
        Assert.All(cancelled.Tasks, t => Assert.Equal(PlanTaskStatus.Cancelled, t.Status));
        Assert.Equal(T0, cancelled.FinishedAt);
        Assert.Throws<PlanRuleException>(() => cancelled.Resume(T0));
        Assert.False(cancelled.StopHandled(T0).NeedsScheduling);
    }

    [Fact]
    public void ThePlanIsCheckedOnlyWhenEveryTaskIsSettled()
    {
        var running = Plan(Task("a")).Submit(requiresApproval: false, T0);
        Assert.Equal("tasks_not_settled", Assert.Throws<PlanRuleException>(() => running.BeginVerification(T0)).Code);
        Assert.Throws<PlanRuleException>(() => running.Complete("report", T0));
    }
}
