using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalRunnerHardeningTests
{
    private sealed class ScriptedJudge(Func<string, Task<EvalVerdict?>> judge) : IEvalJudge
    {
        public int Calls { get; private set; }

        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
        {
            Calls++;
            return judge(answer);
        }
    }

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Add(ref _ticks, step.Ticks), TimeSpan.Zero);
    }

    private sealed class DeleteFailsDriver : IEvalRunDriver
    {
        private readonly FakeEvalDriver _inner;

        public DeleteFailsDriver(FakeEvalDriver inner) => _inner = inner;

        public Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken) => _inner.StartAsync(input, allowsQuestions, sessionId, cancellationToken);

        public Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken) => _inner.GetEventsAsync(runId, cancellationToken);

        public Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken) => _inner.AnswerAsync(runId, toolCallId, selected, cancellationToken);

        public Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken) => _inner.DismissAsync(runId, toolCallId, cancellationToken);

        public Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken) => _inner.GetHistoryAsync(sessionId, cancellationToken);

        public Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken) => _inner.ListAgentsAsync(cancellationToken);

        public Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken) => _inner.CreateFixtureAgentAsync(name, systemPrompt, modelId, cancellationToken);

        public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken) => throw new InvalidOperationException("host down");
    }

    private static (FakeEvalDriver Driver, EvalCase Case) Suite(string output = "ok", decimal cost = 0.01m, bool rubric = false, bool fixture = false)
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run =>
        [
            Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = cost }),
            Ev.Make("RunCompleted", run, "DefaultAgent", 2, new { output }),
        ]);
        var c = new EvalCase("C1", "case", [new EvalStep("hi")], ctx =>
        {
            if (rubric)
            {
                ctx.Checks.Read("reads well", "be polite");
            }
            else
            {
                ctx.Checks.Check("completed", ctx.Turns[0].State == "RunCompleted");
            }

            return Task.CompletedTask;
        }, UsesFixtureAgent: fixture);
        return (driver, c);
    }

    private static EvalRunOptions Options() => new()
    {
        Rounds = 1,
        Concurrency = 1,
        PollInterval = TimeSpan.FromMilliseconds(1),
        RunTimeout = TimeSpan.FromMilliseconds(200),
    };

    [Fact]
    public async Task TheCostOfTheJudge_IsPartOfTheCostOfTheCase_AndCountsTowardsTheBudget()
    {
        var (driver, c) = Suite(rubric: true, cost: 0.1m);
        var judge = new ScriptedJudge(_ => Task.FromResult<EvalVerdict?>(new EvalVerdict(true, "fine", 0.4m)));
        var options = Options();
        options.Rounds = 3;
        options.MaxCostUsd = 0.7m;

        var report = await new EvalRunner(driver, judge).RunAsync([c], options, TestContext.Current.CancellationToken);

        Assert.Equal(0.5m, report.Results[0].Cost);
        Assert.Equal(2, report.Results.Count);
        Assert.Contains("cost", report.BudgetExceeded, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AJudgeThatFails_LeavesTheCheckOpenAndDoesNotFailTheCase()
    {
        var (driver, c) = Suite(rubric: true);
        var judge = new ScriptedJudge(_ => throw new HttpRequestException("503"));

        var report = await new EvalRunner(driver, judge).RunAsync([c], Options(), TestContext.Current.CancellationToken);

        var result = Assert.Single(report.Results);
        Assert.Null(result.Error);
        var check = Assert.Single(result.Checks);
        Assert.Null(check.Passed);
        Assert.Contains("judge", check.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HttpRequestException", check.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACancelledJudge_StillCancelsTheRun()
    {
        var (driver, c) = Suite(rubric: true);
        using var cts = new CancellationTokenSource();
        var judge = new ScriptedJudge(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new EvalRunner(driver, judge).RunAsync([c], Options(), cts.Token));
    }

    [Theory]
    [InlineData(0, 1, null, null)]
    [InlineData(1, 0, null, null)]
    [InlineData(1, 1, -1, null)]
    [InlineData(1, 1, 0, null)]
    [InlineData(1, 1, null, 0)]
    [InlineData(1, 1, null, -5)]
    [InlineData(1000, 1, null, null)]
    [InlineData(1, 500, null, null)]
    public async Task OptionsThatCannotRun_AreRefusedBeforeAnythingStarts(int rounds, int concurrency, int? cost, int? minutes)
    {
        var (driver, c) = Suite();
        var options = Options();
        options.Rounds = rounds;
        options.Concurrency = concurrency;
        options.MaxCostUsd = cost;
        options.MaxMinutes = minutes;

        await Assert.ThrowsAsync<ArgumentException>(() => new EvalRunner(driver, new NoEvalJudge()).RunAsync([c], options, TestContext.Current.CancellationToken));
        Assert.Equal(0, driver.StartCalls);
    }

    [Fact]
    public async Task AFixtureThatCannotBeDeleted_DoesNotThrowTheReportAway_AndIsNamedSoItCanBeSwept()
    {
        var (driver, c) = Suite(fixture: true);

        var report = await new EvalRunner(new DeleteFailsDriver(driver), new NoEvalJudge()).RunAsync([c], Options(), TestContext.Current.CancellationToken);

        Assert.Single(report.Results);
        Assert.Contains(report.Skipped, s => s.Contains("fixture-id", StringComparison.Ordinal) && s.Contains("could not be deleted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAnswerLongerThanTheLimit_IsClippedInTheReport()
    {
        var (driver, c) = Suite(output: new string('x', 50_000));
        var options = Options();
        options.MaxAnswerCharacters = 1000;

        var report = await new EvalRunner(driver, new NoEvalJudge()).RunAsync([c], options, TestContext.Current.CancellationToken);

        var answer = Assert.Single(report.Results[0].Answers);
        Assert.True(answer.Length < 1200);
        Assert.EndsWith("[clipped, 49000 more characters]", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTimeoutOfARun_FollowsTheClockOfTheRunner_NotTheWallClock()
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunStarted", run, "DefaultAgent", 1)]);
        var c = new EvalCase("C1", "never ends", [new EvalStep("hi")], ctx =>
        {
            ctx.Checks.Check("timed out", ctx.Turns[0].State == "Timeout");
            return Task.CompletedTask;
        });
        var clock = new SteppingClock(TimeSpan.FromSeconds(100));
        var options = Options();
        options.RunTimeout = TimeSpan.FromSeconds(170);
        options.PollInterval = TimeSpan.FromMilliseconds(1);

        var report = await new EvalRunner(driver, new NoEvalJudge(), clock).RunAsync([c], options, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Empty(report.Results[0].Failures);
    }

    [Fact]
    public void AReportWithNoResults_IsNotClean_SoAGateCannotPassOnNothing()
    {
        Assert.False(new EvalReport(3, [], []).Clean);
        Assert.False(new EvalReport(3, [], ["C1: no first-level agent for x"], null).Clean);
    }

    [Fact]
    public async Task TheRunner_ReportsProgress_AfterEachCase()
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = 0.25m }), Ev.Make("RunCompleted", run, "DefaultAgent", 2, new { output = "ok" })]);
        var cases = new[] { "A", "B" }.Select(id => new EvalCase(id, "d", [new EvalStep("hi")], ctx => { ctx.Checks.Check("ok", true); return Task.CompletedTask; })).ToList();
        var seen = new List<EvalProgress>();
        var options = Options();
        options.Rounds = 2;

        await new EvalRunner(driver, new NoEvalJudge()).RunAsync(cases, options, TestContext.Current.CancellationToken, seen.Add);

        Assert.Equal(4, seen.Last().TotalCases);
        Assert.Equal(4, seen.Last().CompletedCases);
        Assert.Equal(1.0m, seen.Last().Cost);
        Assert.Contains(seen, p => p.CompletedCases == 0 && p.TotalCases == 4);
        Assert.All(seen, p => Assert.True(p.CompletedCases <= p.TotalCases));
        Assert.Equal(seen.Select(p => p.CompletedCases).OrderBy(x => x), seen.Select(p => p.CompletedCases));
    }
}
