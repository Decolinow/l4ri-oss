using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.Samples.Common;

namespace Lari.Samples.LongTask.Tests;

public sealed class LongTaskTests
{
    private sealed class PassingJudge : IEvalJudge
    {
        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
            => Task.FromResult<EvalVerdict?>(new EvalVerdict(true, "ok"));
    }

    [Fact(Timeout = 120000)]
    public async Task The_plan_finishes_after_a_restart_without_repeating_finished_work()
    {
        var report = await LongTaskApp.RunScenarioAsync(new SampleConsole(output: TextWriter.Null), TestContext.Current.CancellationToken);

        Assert.Equal("AwaitingApproval", report.StatusBeforeApproval);
        Assert.Equal("Completed", report.Status);
        Assert.Equal(2, report.ModelCallsBeforeRestart);
        Assert.Equal(2, report.ModelCallsAfterRestart);
        Assert.Equal([1, 2, 1], new[] { "t1", "t2", "t3" }.Select(id => report.RunsPerTask[id]));
        Assert.All(report.AttemptsPerTask.Values, attempts => Assert.Equal(1, attempts));
    }

    [Fact(Timeout = 120000)]
    public async Task The_benchmark_suite_runs_its_eight_cases_as_plans_against_a_fake_model()
    {
        var host = new LongTaskHost();
        var planner = new ScriptedChatClient("scripted-planner").WhenRequest(_ => ScriptStep.Text(
            $$"""
            {"title":"Case","tasks":[{"id":"t1","title":"Do it","instructions":"Do the goal.","dependsOn":[],
             "assignee":{"kind":"agent","agentId":"{{host.Writer.Id.Value}}","role":""},
             "doneWhen":[{"kind":"rubric","description":"Done","criteria":[{"name":"Result","description":"Complete."}]}],
             "estimatedUsd":0.5}],"outcome":[]}
            """));
        var worker = new ScriptedChatClient().WhenRequest(_ => ScriptStep.Text("Done."));
        var reviewer = new ScriptedChatClient("scripted-reviewer").WhenRequest(_ => ScriptStep.Text(
            """{"scores":[{"criterion":1,"score":9,"reason":"Meets it."}]}"""));
        var clock = new SampleClock();
        using var scheduler = host.StartProcess(worker, reviewer, clock);
        var driver = new PlanEvalDriver(host.Planner(planner), host.Plans, scheduler, SampleHostDefaults.TenantId, "sample-user", clock);

        var report = await new EvalRunner(driver, new PassingJudge()).RunAsync(
            PlanBenchmarkSuite.Cases, PlanBenchmarkSuite.Options(maxCostUsd: 5m), TestContext.Current.CancellationToken);

        Assert.Equal(8, report.Results.Count);
        Assert.True(report.Clean);
    }
}
