using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Plans.Scheduling;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Scheduling;

public sealed class PlanSchedulerTests
{
    private const string Tenant = "t1";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Value { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Value;
    }

    private sealed class FakeExecutor(Clock clock) : IPlanRunExecutor
    {
        public List<PlanRunStart> Starts { get; } = [];
        public List<Guid> Cancelled { get; } = [];
        public TimeSpan? RetryAfter { get; set; }
        public Dictionary<Guid, PlanRunSnapshot> Runs { get; } = [];

        public ValueTask<bool> StartAsync(PlanRunStart start, CancellationToken cancellationToken = default)
        {
            Starts.Add(start);
            Runs[start.RunId] = new PlanRunSnapshot(PlanRunState.Running) { LastActivity = clock.Value };
            return ValueTask.FromResult(true);
        }

        public ValueTask<PlanRunSnapshot> ObserveAsync(WorkPlan plan, PlanTask task, Guid runId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Runs.GetValueOrDefault(runId) ?? new PlanRunSnapshot(PlanRunState.Lost) { Retryable = true });

        public ValueTask<bool> CanContinueAsync(WorkPlan plan, PlanTask task, Guid previousRunId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(false);

        public ValueTask CancelAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
        {
            Cancelled.Add(runId);
            return ValueTask.CompletedTask;
        }

        public void End(PlanRunStart start, PlanRunState state = PlanRunState.Completed, decimal cost = 0, params PlanTaskEffect[] effects)
            => Runs[start.RunId] = new PlanRunSnapshot(state)
            {
                LastActivity = clock.Value,
                Output = "done " + start.Task.Id,
                CostUsd = cost,
                Retryable = true,
                RetryAfter = RetryAfter,
                CappedBy = "iterations",
                Effects = effects
            };

        public PlanRunStart Last(string taskId) => Starts.Last(s => s.Task.Id == taskId);
    }

    private sealed class Verifier : IPlanTaskVerifier
    {
        public ValueTask<PlanVerification> VerifyTaskAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanVerification(PlanVerdict.Satisfied, []));

        public ValueTask<PlanVerification> VerifyPlanAsync(WorkPlan plan, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanVerification(PlanVerdict.Satisfied, []));
    }

    private readonly Clock _clock = new();
    private readonly InMemoryWorkPlanStore _store = new();
    private readonly FakeExecutor _executor;

    public PlanSchedulerTests() => _executor = new FakeExecutor(_clock);

    private PlanScheduler Scheduler() => new(_store, _executor, new PlanSchedulingOptions(), _clock, new Verifier());

    private static PlanTask Step(string id, string? resource = null, params string[] dependsOn)
        => new(id, id, "do " + id, PlanAssignee.Agent(Guid.NewGuid()))
        {
            DependsOn = dependsOn,
            ExclusiveResource = resource,
            DoneWhen = [DoneCheck.Human("looks right")]
        };

    private async Task<WorkPlan> CreateAsync(params PlanTask[] tasks)
    {
        var plan = new WorkPlan(WorkPlan.NewId(), Tenant, "u1", "p", "goal", Guid.NewGuid(), _clock.Value) { Tasks = tasks };
        return await _store.CreateAsync(plan.Submit(requiresApproval: false, _clock.Value), TestContext.Current.CancellationToken);
    }

    private async Task<WorkPlan> ReadAsync(WorkPlan plan)
        => (await _store.GetAsync(Tenant, plan.Id, TestContext.Current.CancellationToken))!;

    private static Task SweepAsync(PlanScheduler scheduler) => scheduler.RunOnceAsync(TestContext.Current.CancellationToken);

    private sealed class BrokenReplanner : IPlanReplanner
    {
        public int Calls { get; private set; }

        public ValueTask<PlanReplan> ReplanAsync(
            WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("No chat client is available for the planner.");
        }
    }

    [Fact]
    public async Task A_replanner_that_fails_pauses_the_plan_instead_of_looping()
    {
        var plan = await CreateAsync(Step("a"));
        var replanner = new BrokenReplanner();
        using var scheduler = new PlanScheduler(_store, _executor, new PlanSchedulingOptions(), _clock, new Verifier(), replanner);
        await SweepAsync(scheduler);
        var current = await ReadAsync(plan);
        var failed = current.FindTask("a")!.Fail(TaskAttemptEndReason.Error, _clock.Value);
        await _store.TryUpdateAsync(current.WithTask(failed, _clock.Value), current.Version, TestContext.Current.CancellationToken);

        await SweepAsync(scheduler);
        await SweepAsync(scheduler);

        var paused = await ReadAsync(plan);
        Assert.Equal(WorkPlanStatus.Paused, paused.Status);
        Assert.Equal(PlanPausedReason.NeedsInput, paused.PausedReason);
        Assert.Equal(1, replanner.Calls);
    }

    private sealed class StrictVerifier : IPlanTaskVerifier
    {
        public int PlanChecks { get; private set; }

        public ValueTask<PlanVerification> VerifyTaskAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanVerification(PlanVerdict.Satisfied, []));

        public ValueTask<PlanVerification> VerifyPlanAsync(WorkPlan plan, CancellationToken cancellationToken = default)
        {
            PlanChecks++;
            return ValueTask.FromResult(new PlanVerification(
                PlanVerdict.NeedsRevision, [new("complete", false, "A part is missing.")], 0.08m));
        }
    }

    private sealed class NoChangeReplanner : IPlanReplanner
    {
        public ValueTask<PlanReplan> ReplanAsync(
            WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanReplan([], "Nothing to change."));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resuming_after_a_failed_final_check_completes_without_checking_again(bool withReplanner)
    {
        var token = TestContext.Current.CancellationToken;
        var verifier = new StrictVerifier();
        var plan = await _store.CreateAsync(new WorkPlan(WorkPlan.NewId(), Tenant, "u1", "p", "goal", Guid.NewGuid(), _clock.Value)
        {
            Tasks = [Step("a")],
            Outcome = new AgentOutcome([new OutcomeCriterion("complete", "Everything is there")])
        }.Submit(requiresApproval: false, _clock.Value), token);
        using var scheduler = new PlanScheduler(_store, _executor, new PlanSchedulingOptions(), _clock, verifier,
            withReplanner ? new NoChangeReplanner() : null);
        await SweepAsync(scheduler);
        _executor.End(_executor.Last("a"));
        await SweepAsync(scheduler);
        await SweepAsync(scheduler);

        var paused = await ReadAsync(plan);
        Assert.Equal(WorkPlanStatus.Paused, paused.Status);
        Assert.Equal("A part is missing.", Assert.Single(paused.FinalCheck!.Failed).Reason);

        await _store.TryUpdateAsync(paused.Resume(_clock.Value), paused.Version, token);
        await SweepAsync(scheduler);

        var done = await ReadAsync(plan);
        Assert.Equal(WorkPlanStatus.Completed, done.Status);
        Assert.Contains("A part is missing.", done.FinalReport);
        Assert.Equal(1, verifier.PlanChecks);
    }

    [Fact]
    public async Task Diamond_runs_two_in_parallel_and_completes()
    {
        var plan = await CreateAsync(Step("a"), Step("b", null, "a"), Step("c", null, "a"), Step("d", null, "b", "c"));
        using var scheduler = Scheduler();

        await SweepAsync(scheduler);
        Assert.Equal(["a"], _executor.Starts.Select(s => s.Task.Id));
        _executor.End(_executor.Last("a"));
        await SweepAsync(scheduler);
        Assert.Equal(["a", "b", "c"], _executor.Starts.Select(s => s.Task.Id));
        _executor.End(_executor.Last("b"));
        _executor.End(_executor.Last("c"));
        await SweepAsync(scheduler);
        Assert.Contains("done b", _executor.Last("d").Input);
        _executor.End(_executor.Last("d"));
        await SweepAsync(scheduler);

        Assert.Equal(WorkPlanStatus.Completed, (await ReadAsync(plan)).Status);
    }

    [Fact]
    public async Task Exclusive_resource_is_used_by_one_task_at_a_time()
    {
        await CreateAsync(Step("a", PlanConstants.GpuResource), Step("b", PlanConstants.GpuResource));
        using var scheduler = Scheduler();

        await SweepAsync(scheduler);
        await SweepAsync(scheduler);

        Assert.Single(_executor.Starts);
    }

    [Fact]
    public async Task Lost_run_is_redone_by_another_node_without_using_an_attempt_and_keeps_effects()
    {
        var plan = await CreateAsync(Step("a"));
        using var first = Scheduler();
        await SweepAsync(first);
        var run = _executor.Starts[0];
        _executor.End(run, PlanRunState.Lost, 0, new PlanTaskEffect("send_mail", "sent the report", run.RunId, _clock.Value));

        using var second = Scheduler();
        await SweepAsync(second);
        _clock.Value += TimeSpan.FromMinutes(1);
        await SweepAsync(second);

        var attempt = Assert.Single((await ReadAsync(plan)).Tasks[0].Attempts);
        Assert.Equal(2, attempt.RunIds.Count);
        Assert.Contains("Do not repeat them", _executor.Starts[1].Input);
        Assert.Contains("sent the report", _executor.Starts[1].Input);
    }

    [Fact]
    public async Task Capped_run_is_continued_inside_the_same_attempt()
    {
        var plan = await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        _executor.End(_executor.Starts[0], PlanRunState.Capped);

        await SweepAsync(scheduler);

        var attempt = Assert.Single((await ReadAsync(plan)).Tasks[0].Attempts);
        Assert.Equal(1, attempt.Continuations);
        Assert.Equal(2, _executor.Starts.Count);
    }

    [Fact]
    public async Task Provider_error_waits_before_it_is_retried()
    {
        await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        _executor.End(_executor.Starts[0], PlanRunState.Failed);

        await SweepAsync(scheduler);
        Assert.Single(_executor.Starts);
        _clock.Value += TimeSpan.FromMinutes(1);
        await SweepAsync(scheduler);

        Assert.Equal(2, _executor.Starts.Count);
    }

    [Theory]
    [InlineData(120, 120)] // longer than the 10 s backoff: waited in full
    [InlineData(3600, 300)] // longer than MaxRetryDelay: capped
    [InlineData(1, 10)] // shorter than the backoff: the backoff stays
    public async Task Provider_retry_after_sets_the_wait(int askedSeconds, int waitSeconds)
    {
        await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        _executor.RetryAfter = TimeSpan.FromSeconds(askedSeconds);
        _executor.End(_executor.Starts[0], PlanRunState.Failed);
        await SweepAsync(scheduler);

        _clock.Value += TimeSpan.FromSeconds(waitSeconds - 1);
        await SweepAsync(scheduler);
        Assert.Single(_executor.Starts);
        _clock.Value += TimeSpan.FromSeconds(1);
        await SweepAsync(scheduler);

        Assert.Equal(2, _executor.Starts.Count);
    }

    [Fact]
    public void Run_error_keeps_the_retry_after_of_the_provider_through_serialization()
    {
        var error = AgentRunError.FromException(
            new LariException(LariErrorCategory.RateLimited, "429") { RetryAfter = TimeSpan.FromSeconds(42) });

        var read = JsonSerializer.Deserialize<AgentRunError>(JsonSerializer.Serialize(error));

        Assert.Equal(TimeSpan.FromSeconds(42), read!.RetryAfter);
    }

    [Fact]
    public async Task A_rate_limited_task_waits_longer_each_time_and_fails_when_the_retries_end()
    {
        var submitted = new WorkPlan(WorkPlan.NewId(), Tenant, "u1", "p", "goal", Guid.NewGuid(), _clock.Value)
        {
            Tasks = [Step("a")],
            Limits = new PlanLimits { MaxInfraRetries = 2 }
        }.Submit(requiresApproval: false, _clock.Value);
        var plan = await _store.CreateAsync(submitted, TestContext.Current.CancellationToken);
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);

        foreach (var (wait, runs) in new[] { (10, 1), (20, 2) })
        {
            _executor.End(_executor.Last("a"), PlanRunState.Failed);
            await SweepAsync(scheduler);
            _clock.Value += TimeSpan.FromSeconds(wait - 1);
            await SweepAsync(scheduler);
            Assert.Equal(runs, _executor.Starts.Count);
            _clock.Value += TimeSpan.FromSeconds(1);
            await SweepAsync(scheduler);
            Assert.Equal(runs + 1, _executor.Starts.Count);
        }

        _executor.End(_executor.Last("a"), PlanRunState.Failed);
        await SweepAsync(scheduler);

        var current = await ReadAsync(plan);
        Assert.Equal(PlanTaskStatus.Failed, current.Tasks[0].Status);
        Assert.Single(current.Tasks[0].Attempts);
        Assert.Equal(WorkPlanStatus.Paused, current.Status);
        Assert.Equal(3, _executor.Starts.Count);
    }

    private sealed class ApprovalReplanner : IPlanReplanner
    {
        public ValueTask<PlanReplan> ReplanAsync(
            WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlanReplan(
                [new PlanOperation(PlanOperationKind.EditTask, "a") { Instructions = "do it another way" }],
                "Another way.", RequiresApproval: true));
    }

    [Fact]
    public async Task A_replan_that_needs_approval_starts_nothing_until_it_is_approved()
    {
        var plan = await CreateAsync(Step("a"));
        using var scheduler = new PlanScheduler(
            _store, _executor, new PlanSchedulingOptions(), _clock, new Verifier(), new ApprovalReplanner());
        await SweepAsync(scheduler);
        var current = await ReadAsync(plan);
        var failed = current.FindTask("a")!.Fail(TaskAttemptEndReason.Error, _clock.Value);
        await _store.TryUpdateAsync(current.WithTask(failed, _clock.Value), current.Version, TestContext.Current.CancellationToken);

        await SweepAsync(scheduler);
        await SweepAsync(scheduler);

        var waiting = await ReadAsync(plan);
        Assert.Equal(WorkPlanStatus.AwaitingApproval, waiting.Status);
        Assert.Equal(1, waiting.ReplanCount);
        Assert.Single(_executor.Starts);

        await _store.TryUpdateAsync(
            waiting.Approve("u1", waiting.Version, _clock.Value), waiting.Version, TestContext.Current.CancellationToken);
        await SweepAsync(scheduler);

        Assert.Equal(2, _executor.Starts.Count);
        Assert.Equal("do it another way", _executor.Last("a").Task.Instructions);
    }

    [Fact]
    public async Task Stalled_run_is_cancelled()
    {
        await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        _clock.Value += TimeSpan.FromMinutes(31);

        await SweepAsync(scheduler);

        Assert.Contains(_executor.Starts[0].RunId, _executor.Cancelled);
    }

    [Fact]
    public async Task Budget_pauses_the_plan_and_a_raised_limit_resumes_it()
    {
        var plan = await CreateAsync(Step("a"), Step("b", null, "a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        _executor.End(_executor.Starts[0], cost: 25);
        await SweepAsync(scheduler);

        var paused = await ReadAsync(plan);
        Assert.Equal(PlanPausedReason.Budget, paused.PausedReason);
        Assert.Single(_executor.Starts);
        var raised = paused with { Limits = paused.Limits with { MaxPlanCostUsd = 50 } };
        await _store.TryUpdateAsync(raised.Resume(_clock.Value), paused.Version, TestContext.Current.CancellationToken);
        await SweepAsync(scheduler);

        Assert.Equal("b", _executor.Starts[^1].Task.Id);
    }

    [Fact]
    public async Task A_pause_that_lets_the_last_task_finish_completes_the_plan()
    {
        var plan = await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        var running = await ReadAsync(plan);
        await _store.TryUpdateAsync(running.Pause(PlanPausedReason.User, stopRunning: false, _clock.Value), running.Version,
            TestContext.Current.CancellationToken);
        _executor.End(_executor.Starts[0]);

        await SweepAsync(scheduler);

        Assert.Equal(WorkPlanStatus.Completed, (await ReadAsync(plan)).Status);
    }

    [Fact]
    public async Task Pause_now_stops_the_run_without_using_an_attempt()
    {
        var plan = await CreateAsync(Step("a"));
        using var scheduler = Scheduler();
        await SweepAsync(scheduler);
        var running = await ReadAsync(plan);
        await _store.TryUpdateAsync(running.Pause(PlanPausedReason.User, stopRunning: true, _clock.Value), running.Version,
            TestContext.Current.CancellationToken);

        await SweepAsync(scheduler);

        var task = (await ReadAsync(plan)).Tasks[0];
        Assert.Equal(PlanTaskStatus.Ready, task.Status);
        Assert.NotNull(task.OpenAttempt);
        Assert.Equal(0, task.OpenAttempt!.InfraRetries);
        Assert.Contains(_executor.Starts[0].RunId, _executor.Cancelled);
    }
}
