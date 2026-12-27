using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalMatrixTests
{
    private sealed class Judge : IEvalJudge
    {
        public List<string> Seen { get; } = [];

        public Task<EvalVerdict?> JudgeAsync(string rubric, string input, string answer, CancellationToken cancellationToken)
        {
            Seen.Add(answer);
            return Task.FromResult<EvalVerdict?>(new EvalVerdict(answer.StartsWith("good", StringComparison.Ordinal), "r", 0.5m));
        }
    }

    private sealed class Variants : IEvalVariantProvider
    {
        public int Disposed { get; private set; }

        public Task<IEvalVariant> CreateAsync(EvalMatrixCell cell, CancellationToken cancellationToken)
        {
            if (cell.Model == "broken")
            {
                throw new InvalidOperationException("no such model");
            }

            var driver = new FakeEvalDriver();
            driver.Agents.Add(new("DefaultAgent", true, true));
            driver.Scripts.Add(run =>
            [
                Ev.Make("UsageRecorded", run, "DefaultAgent", 1, new { estimatedCost = 0.01m }),
                Ev.Make("RunCompleted", run, "DefaultAgent", 2, new { output = cell.Model + " " + cell.Effort }),
            ]);
            return Task.FromResult<IEvalVariant>(new Variant(this, driver));
        }

        private sealed class Variant(Variants owner, IEvalRunDriver driver) : IEvalVariant
        {
            public IEvalRunDriver Driver => driver;

            public ValueTask DisposeAsync()
            {
                owner.Disposed++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static readonly EvalCase Case = new("C1", "case", [new EvalStep("hi")], ctx =>
    {
        ctx.Checks.Read("reads well", "be polite");
        return Task.CompletedTask;
    });

    private static EvalRunOptions Options(params EvalMatrixCell[] cells) => new()
    {
        Rounds = 1,
        MaxMatrixRounds = 4,
        Concurrency = 1,
        PollInterval = TimeSpan.FromMilliseconds(1),
        Matrix = cells,
    };

    [Fact]
    public async Task RunsEveryCellAddsTheSuggestedRoundsAndKeepsJudgeCostOutOfTaskCost()
    {
        var variants = new Variants();
        var judge = new Judge();

        var report = await new EvalRunner(new FakeEvalDriver(), judge).RunMatrixAsync(
            [Case], Options(new("good", "low"), new("bad", "high"), new("broken")), variants, TestContext.Current.CancellationToken);

        var good = report.Cells[0];
        Assert.Equal(4, good.Runs);
        Assert.Equal([1, 2, 3, 4], good.Report.Results.Select(r => r.Round));
        Assert.Equal(4, good.Completed);
        Assert.Equal(1d, good.Score);
        Assert.Equal(0.01m, good.CostPerCompletedTask);
        Assert.NotNull(good.MedianSeconds);
        Assert.Null(report.Cells[1].CostPerCompletedTask);
        Assert.NotNull(report.Cells[2].Error);
        Assert.Equal(2, variants.Disposed);
        Assert.Equal(report.Cells.Sum(c => c.Runs), judge.Seen.Count);
        Assert.Contains("| good | low | - | 4 | 4 |", EvalReportExporter.MatrixToMarkdown(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResumedSweep_KeepsTheFinishedCellAndRunsOnlyTheNewOne()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await new EvalRunner(new FakeEvalDriver(), new Judge()).RunMatrixAsync([Case], Options(new EvalMatrixCell("good")), new Variants(), ct);
        var variants = new Variants();
        var judge = new Judge();
        var options = Options(new EvalMatrixCell("good"), new EvalMatrixCell("bad"));
        options.Resume = first;

        var report = await new EvalRunner(new FakeEvalDriver(), judge).RunMatrixAsync([Case], options, variants, ct);

        Assert.Equal(first.Cells[0].Report.Results, report.Cells[0].Report.Results);
        Assert.Equal(1, variants.Disposed);
        Assert.Equal(report.Cells[1].Runs, judge.Seen.Count);
    }

    [Fact]
    public async Task ASweepStoppedByItsCostCeiling_DeletesTheCopies_AndResumesWithoutRepeatingCells()
    {
        var ct = TestContext.Current.CancellationToken;
        var variants = new Variants();
        var options = Options(new EvalMatrixCell("good"), new EvalMatrixCell("bad"));
        options.MaxCostUsd = 0.01m;

        var first = await new EvalRunner(new FakeEvalDriver(), new Judge()).RunMatrixAsync([Case], options, variants, ct);

        Assert.NotNull(first.BudgetExceeded);
        Assert.Equal(1, first.Cells[0].Runs);
        Assert.Equal(0, first.Cells[1].Runs);
        Assert.Equal(1, variants.Disposed);

        options.MaxCostUsd = null;
        options.Resume = first;
        var resumed = await new EvalRunner(new FakeEvalDriver(), new Judge()).RunMatrixAsync([Case], options, new Variants(), ct);

        Assert.Null(resumed.BudgetExceeded);
        Assert.Equal(Enumerable.Range(1, resumed.Cells[0].Runs), resumed.Cells[0].Report.Results.Select(r => r.Round));
        Assert.True(resumed.Cells[1].Runs > 0);
    }

    [Fact]
    public async Task TheJobServiceRunsASweepAndSavesItsReport()
    {
        var store = new InMemoryEvalStore();
        var service = new EvalJobService(TimeProvider.System, store);
        var variants = new Variants();

        var job = service.StartMatrix("t", "u", [Case], variants, new Judge(), Options(new EvalMatrixCell("good"), new EvalMatrixCell("bad")))!;

        EvalRunRecord? record = null;
        for (var i = 0; i < 500 && record?.State is null or nameof(EvalJobState.Running); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            record = await store.GetRunAsync("t", job.Id, TestContext.Current.CancellationToken);
        }

        Assert.Equal(nameof(EvalJobState.Completed), record!.State);
        Assert.Null(record.Report);
        Assert.Equal(2, record.Matrix!.Cells.Count);
        Assert.Equal(2, variants.Disposed);
        Assert.Contains("| good |", EvalReportExporter.ToMarkdown(record), StringComparison.Ordinal);
        Assert.Contains("\"matrix\"", EvalReportExporter.ToJson(record), StringComparison.Ordinal);
        Assert.Equal(record.Matrix.TotalCost, EvalAuditEntry.From(record).TotalCost);
    }

    [Fact]
    public void TheJobServiceRefusesAMatrixOnTheSingleRunPathAndABaselineOnASweep()
    {
        var service = new EvalJobService(TimeProvider.System, new InMemoryEvalStore());

        Assert.Throws<ArgumentException>(() => service.Start("t", "u", [Case], new FakeEvalDriver(), new Judge(), Options(new EvalMatrixCell("good"))));
        var options = Options(new EvalMatrixCell("good"));
        options.Baseline = new EvalReport(1, [], [], null);
        Assert.Throws<ArgumentException>(() => service.StartMatrix("t", "u", [Case], new Variants(), new Judge(), options));
    }

    [Fact]
    public void AnEstimateWithoutEarlierRunsHasNoCost()
    {
        var options = Options(new EvalMatrixCell("good"), new EvalMatrixCell("bad"));

        var estimate = EvalSweepEstimate.From([Case], options, []);

        Assert.Null(estimate.EstimatedCostUsd);
        Assert.Equal(2 * options.Rounds, estimate.Runs);
        Assert.Equal(2, estimate.CellsWithoutHistory);
    }

    [Fact]
    public async Task ARunWithoutAMatrixRefusesMatrixOptions()
        => await Assert.ThrowsAsync<ArgumentException>(() => new EvalRunner(new FakeEvalDriver(), new Judge())
            .RunAsync([Case], Options(new EvalMatrixCell("good")), TestContext.Current.CancellationToken));
}
