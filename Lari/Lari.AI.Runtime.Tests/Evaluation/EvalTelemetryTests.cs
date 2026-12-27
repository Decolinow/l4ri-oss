using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalTelemetryTests
{
    private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value?.ToString();
            }
        }

        return null;
    }

    [Fact]
    public async Task ACase_RecordsItsDurationAndCost_AndAnActivity_AllMarkedAsEval()
    {
        var caseId = "T-" + Guid.NewGuid().ToString("N");
        var durations = new List<(double Value, string? Outcome, string? Eval)>();
        var costs = new List<(double Value, string? Eval)>();
        var activities = new List<(string? CaseId, string? Eval)>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name is "lari.evals.case.duration" or "lari.evals.cost")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            lock (durations)
            {
                if (instrument.Name == "lari.evals.case.duration")
                {
                    durations.Add((value, Tag(tags, "outcome"), Tag(tags, "eval")));
                }
                else
                {
                    costs.Add((value, Tag(tags, "eval")));
                }
            }
        });
        meters.Start();
        using var traces = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "lari.eval.case")
                {
                    lock (activities)
                    {
                        activities.Add((activity.GetTagItem("eval.case_id")?.ToString(), activity.GetTagItem("eval")?.ToString()));
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(traces);

        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run =>
        [
            Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = 0.25 }),
            Ev.Make("RunCompleted", run, "DefaultAgent", 2, new { output = "ok" }),
        ]);
        var passing = new EvalCase(caseId, "case", [new EvalStep("hi")], ctx =>
        {
            ctx.Checks.Check("completed", ctx.Turns[0].State == "RunCompleted");
            return Task.CompletedTask;
        });
        var failing = passing with { Id = caseId + "-bad", Grade = ctx => { ctx.Checks.Check("never", false); return Task.CompletedTask; } };

        await new EvalRunner(driver, new NoEvalJudge()).RunAsync([passing, failing],
            new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) },
            TestContext.Current.CancellationToken);
        meters.RecordObservableInstruments();

        lock (durations)
        {
            Assert.Contains(durations, d => d.Outcome == "passed" && d.Eval == "true");
            Assert.Contains(durations, d => d.Outcome == "failed" && d.Eval == "true");
            Assert.Contains(costs, c => c.Value >= 0.25 && c.Eval == "true");
        }

        lock (activities)
        {
            Assert.Contains(activities, a => a.CaseId == caseId && a.Eval == "True");
            Assert.Contains(activities, a => a.CaseId == caseId + "-bad");
        }
    }

    [Fact]
    public async Task AJob_CountsItsOutcome_AsAnEvalJob()
    {
        var outcomes = new List<(long Value, string? Outcome, string? Eval)>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.evals.jobs")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        meters.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            lock (outcomes)
            {
                outcomes.Add((value, Tag(tags, "outcome"), Tag(tags, "eval")));
            }
        });
        meters.Start();
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "ok" })]);
        var one = new EvalCase("J-1", "case", [new EvalStep("hi")], ctx => { ctx.Checks.Check("done", true); return Task.CompletedTask; });
        var jobs = new EvalJobService(TimeProvider.System, new InMemoryEvalStore());

        var job = jobs.Start("tenant", "user", [one], driver, new NoEvalJudge(),
            new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) });
        Assert.NotNull(job);
        // The job is counted after its state changes, so wait for the measurement and not only for the state.
        bool Counted()
        {
            lock (outcomes)
            {
                return outcomes.Any(o => o.Outcome == "completed");
            }
        }

        for (var i = 0; i < 500 && !Counted(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        lock (outcomes)
        {
            Assert.Contains(outcomes, o => o.Value == 1 && o.Outcome == "completed" && o.Eval == "true");
        }
    }
}
