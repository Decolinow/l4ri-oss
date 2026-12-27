using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalComparisonTests
{
    private static EvalCaseResult Result(string id, int round, bool pass, decimal cost = 0.1m, string? error = null)
        => new(id, round, [new EvalCheck("c", pass, "")], cost, error, ["a"]);

    private static EvalReport Report(int rounds, params (string Id, int Passed)[] cases)
        => new(rounds, cases.SelectMany(c => Enumerable.Range(1, rounds).Select(r => Result(c.Id, r, r <= c.Passed))).ToList(), []);

    [Fact]
    public void TheComparison_SaysWhichCasesGotWorse_BetterOrAreNew()
    {
        var before = Report(4, ("A", 4), ("B", 2), ("C", 4), ("GONE", 4));
        var after = Report(4, ("A", 1), ("B", 4), ("C", 4), ("NEW", 4));

        var result = EvalReportComparer.Compare(before, after);

        Assert.Equal(EvalCaseTrend.Regressed, result.Cases.Single(c => c.CaseId == "A").Trend);
        Assert.Equal(EvalCaseTrend.Improved, result.Cases.Single(c => c.CaseId == "B").Trend);
        Assert.Equal(EvalCaseTrend.Unchanged, result.Cases.Single(c => c.CaseId == "C").Trend);
        Assert.Equal(EvalCaseTrend.New, result.Cases.Single(c => c.CaseId == "NEW").Trend);
        Assert.Equal(EvalCaseTrend.Removed, result.Cases.Single(c => c.CaseId == "GONE").Trend);
        Assert.Equal(["A"], result.RegressedCases);
        Assert.Equal(["B"], result.ImprovedCases);
        Assert.Equal(["A", "B", "C", "GONE", "NEW"], result.Cases.Select(c => c.CaseId));
    }

    [Fact]
    public void ADropWithinTheTolerance_IsNotARegression_AndOneBeyondItIs()
    {
        var before = Report(4, ("A", 4));

        Assert.False(EvalRegression.Evaluate(before, Report(4, ("A", 3))).Regressed);
        Assert.True(EvalRegression.Evaluate(before, Report(4, ("A", 2))).Regressed);
        Assert.False(EvalRegression.Evaluate(before, Report(4, ("A", 2)), 0.5).Regressed);
    }

    [Fact]
    public void ACaseThatNowErrors_CountsAsFailedAndSoRegresses()
    {
        var before = Report(2, ("A", 2));
        var after = new EvalReport(2, [new("A", 1, [], 0m, "HttpRequestException: down", []), new("A", 2, [], 0m, "HttpRequestException: down", [])], []);

        var verdict = EvalRegression.Evaluate(before, after);

        Assert.True(verdict.Regressed);
        Assert.Equal(["A"], verdict.RegressedCases);
    }

    [Fact]
    public void ACaseTheRunNeverReached_IsMissing_NotRegressed_AndTheRunIsIncomplete()
    {
        var before = Report(1, ("A", 1), ("B", 1));
        var after = new EvalReport(1, [Result("A", 1, true)], [], "cost budget of 1 USD reached");

        var verdict = EvalRegression.Evaluate(before, after);

        Assert.False(verdict.Regressed);
        Assert.Equal(["B"], verdict.MissingCases);
        Assert.True(verdict.Incomplete);
    }

    [Fact]
    public void ACostThatGrewByHalfAgain_IsFlagged_WithoutBeingARegression()
    {
        var before = new EvalReport(1, [Result("A", 1, true, 0.10m)], []);
        var after = new EvalReport(1, [Result("A", 1, true, 0.20m)], []);

        var c = Assert.Single(EvalReportComparer.Compare(before, after).Cases);

        Assert.True(c.CostIncreased);
        Assert.Equal(EvalCaseTrend.Unchanged, c.Trend);
    }

    [Fact]
    public void TheFailedCases_AreTheOnesWithAFailedCheckOrAnError_AndTheUnfinishedOnesAreTheOnesTheBudgetCutOff()
    {
        var report = new EvalReport(2,
        [
            Result("A", 1, true), Result("A", 2, false),
            Result("B", 1, true), Result("B", 2, true),
            new("C", 1, [], 0m, "boom", []),
            Result("D", 1, true),
        ], ["E: no first-level agent for x"], "time budget of 1 minutes reached");

        Assert.Equal(["A", "C"], EvalRetry.FailedCaseIds(report));
        Assert.Equal(["C", "D"], EvalRetry.UnfinishedCaseIds(report, ["A", "B", "C", "D", "E"]));
        Assert.Equal(["A", "C", "D"], EvalRetry.CasesToRepeat(report, ["A", "B", "C", "D", "E"], includeUnfinished: true));
        Assert.Equal(["A", "C"], EvalRetry.CasesToRepeat(report, ["A", "B", "C", "D", "E"], includeUnfinished: false));
    }

    private static async Task<EvalJob> Finish(EvalJobService service, EvalJob job, InMemoryEvalStore store)
    {
        for (var i = 0; i < 500 && (await store.GetRunAsync(job.TenantId, job.Id, TestContext.Current.CancellationToken))?.State == nameof(EvalJobState.Running); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        for (var i = 0; i < 500 && job.State == EvalJobState.Running; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return job;
    }

    private static (FakeEvalDriver Driver, EvalCase Case) Failing()
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "ok" })]);
        return (driver, new EvalCase("A", "d", [new EvalStep("hi")], ctx => { ctx.Checks.Check("no", false); return Task.CompletedTask; }));
    }

    [Fact]
    public async Task AJobMeasuredAgainstABaseline_EndsRegressed_AndKeepsTheLinkAndTheMetadataInTheStoredRecord()
    {
        var store = new InMemoryEvalStore();
        var service = new EvalJobService(TimeProvider.System, store);
        var (driver, c) = Failing();
        var options = new EvalRunOptions
        {
            Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200),
            Baseline = Report(1, ("A", 1)), ResumedFromRunId = "earlier", Metadata = new Dictionary<string, string> { ["promptHash"] = "abc", ["model"] = "m1" },
        };

        var job = service.Start("t", "u", [c], driver, new NoEvalJudge(), options)!;
        await Finish(service, job, store);

        Assert.Equal(EvalJobState.Regressed, job.State);
        Assert.Equal(["A"], job.Regression!.RegressedCases);
        var record = job.ToRecord();
        Assert.Equal("Regressed", record.State);
        Assert.Equal("earlier", record.ResumedFromRunId);
        Assert.Equal("abc", record.Metadata!["promptHash"]);
        Assert.NotNull(job.Progress);
        Assert.Equal(1, job.Progress!.CompletedCases);
    }

    [Fact]
    public async Task AJobWithoutABaseline_NeverEndsRegressed()
    {
        var store = new InMemoryEvalStore();
        var service = new EvalJobService(TimeProvider.System, store);
        var (driver, c) = Failing();

        var job = service.Start("t", "u", [c], driver, new NoEvalJudge(),
            new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) })!;
        await Finish(service, job, store);

        Assert.Equal(EvalJobState.Completed, job.State);
        Assert.Null(job.Regression);
    }

    [Fact]
    public async Task StartingAJobWithOptionsThatCannotRun_Throws_AndStartsNothing()
    {
        var service = new EvalJobService(TimeProvider.System, new InMemoryEvalStore());
        var (driver, c) = Failing();

        Assert.Throws<ArgumentException>(() => service.Start("t", "u", [c], driver, new NoEvalJudge(), new EvalRunOptions { Rounds = 0 }));
        Assert.Empty(await service.ListAsync("t", 10, TestContext.Current.CancellationToken));
    }
}

public sealed class EvalPromptHashTests
{
    [Fact]
    public void TheHash_IgnoresOrderKeyCaseAndLineEndings_ButNotAnyOtherChange()
    {
        var a = EvalPromptHash.Compute([new("b", "two\r\nlines"), new("A", "one")]);
        var same = EvalPromptHash.Compute([new("a", "one"), new("B", "two\nlines")]);

        Assert.Equal(a, same);
        Assert.Equal(64, a.Length);
        Assert.NotEqual(a, EvalPromptHash.Compute([new("a", "one"), new("b", "two\nlines ")]));
        Assert.NotEqual(a, EvalPromptHash.Compute([new("a", "one")]));
    }

    [Fact]
    public void TheBoundaryBetweenAKeyAndATextCannotBeFaked()
    {
        Assert.NotEqual(
            EvalPromptHash.Compute([new("ab", "c")]),
            EvalPromptHash.Compute([new("a", "bc")]));
        Assert.NotEqual(EvalPromptHash.Compute([]), EvalPromptHash.Compute([new("a", "")]));
    }
}

public sealed class EvalLanguageGraderTests
{
    private const string Pt = "Aqui está o resumo da campanha: o time vai publicar o conteúdo com uma chamada para a loja e sem promessas que não possa cumprir.";
    private const string En = "Here is the summary of the campaign: the team will publish the content with a call to the store and without promises it cannot keep.";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    public void ARepeatedText_KeepsItsLanguage(int times)
    {
        var pt = string.Join(' ', Enumerable.Repeat(Pt, times));
        var en = string.Join(' ', Enumerable.Repeat(En, times));

        Assert.True(EvalText.LooksPortuguese(pt));
        Assert.False(EvalText.LooksEnglish(pt));
        Assert.True(EvalText.LooksEnglish(en));
        Assert.False(EvalText.LooksPortuguese(en));
    }

    [Theory]
    [InlineData(Pt)]
    [InlineData(En)]
    [InlineData("")]
    [InlineData("391")]
    [InlineData("| a | b |\n| 1 | 2 |")]
    public void TheCaseOfTheText_NeverChangesTheVerdict_AndNoTextIsBothLanguages(string text)
    {
        Assert.Equal(EvalText.LooksPortuguese(text), EvalText.LooksPortuguese(text.ToUpperInvariant()));
        Assert.Equal(EvalText.LooksEnglish(text), EvalText.LooksEnglish(text.ToUpperInvariant()));
        Assert.False(EvalText.LooksPortuguese(text) && EvalText.LooksEnglish(text));
    }

    [Fact]
    public void ALongListingWithAFewStrayMarkerWords_DoesNotPassAsWrittenInALanguage()
    {
        var listing = string.Join(' ', Enumerable.Range(0, 400).Select(i => "item" + i)) + " the and in";

        Assert.False(EvalText.LooksEnglish(listing));
        Assert.True(EvalText.LooksEnglish("the and in"));
    }

    [Fact]
    public void ALongPortugueseAnswerWithAnEnglishBrandName_StillCountsAsPortuguese()
    {
        var text = string.Join(' ', Enumerable.Repeat(Pt, 10)) + " Black Friday Sale";

        Assert.True(EvalText.LooksPortuguese(text));
    }
}

public sealed class EvalReportPagingTests
{
    private static EvalReport Big()
        => new(3, Enumerable.Range(1, 120).SelectMany(i => Enumerable.Range(1, 3).Select(r =>
            new EvalCaseResult($"C{i:000}", r, [new EvalCheck("c", r != 2 || i % 10 != 0, "")], 0.01m, null, ["a"]))).ToList(), []);

    [Fact]
    public void Pages_CoverEveryResultOnceInOrder_AndSayWhereTheNextOneStarts()
    {
        var report = Big();
        var seen = new List<string>();
        var page = EvalReportPaging.Page(report, 0, 200);
        seen.AddRange(page.Items.Select(r => $"{r.CaseId}/{r.Round}"));
        while (page.HasMore)
        {
            page = EvalReportPaging.Page(report, page.NextSkip!.Value, 200);
            seen.AddRange(page.Items.Select(r => $"{r.CaseId}/{r.Round}"));
        }

        Assert.Equal(360, page.Total);
        Assert.Equal(360, seen.Count);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        Assert.Equal(seen.Order(StringComparer.Ordinal), seen);
        Assert.Null(page.NextSkip);
    }

    [Theory]
    [InlineData(-5, 0, 0, 50)]
    [InlineData(0, 0, 0, 50)]
    [InlineData(10, 9999, 10, 200)]
    public void ANegativeSkipOrAnImpossiblePageSize_IsClampedNotRejected(int skip, int take, int expectedSkip, int expectedTake)
    {
        var page = EvalReportPaging.Page(Big(), skip, take);

        Assert.Equal(expectedSkip, page.Skip);
        Assert.Equal(expectedTake, page.Take);
    }

    [Fact]
    public void TheFailedFilter_AndTheCaseFilter_NarrowThePageAndItsTotal()
    {
        var failed = EvalReportPaging.Page(Big(), onlyFailed: true);

        Assert.Equal(12, failed.Total);
        Assert.All(failed.Items, r => Assert.Equal(2, r.Round));
        Assert.Equal(3, EvalReportPaging.Page(Big(), caseId: "C005").Total);
        Assert.Equal(0, EvalReportPaging.Page(Big(), caseId: "NOPE").Total);
        Assert.Empty(EvalReportPaging.Page(Big(), 1000).Items);
    }
}

public sealed class EvalClippingTests
{
    [Fact]
    public void AClippedAnswer_NeverEndsInTheMiddleOfAWord_SoAHalfEmailCannotSlipPastTheMasker()
    {
        var text = new string('x', 90) + " write to ana.souza@example.com for details";

        var clipped = EvalRunner.Clip(text, 105);

        Assert.DoesNotContain("ana.sou", clipped, StringComparison.Ordinal);
        Assert.Contains("[clipped,", clipped, StringComparison.Ordinal);
    }

    [Fact]
    public void ATextWithinTheLimit_IsReturnedUnchanged_AndASurrogatePairIsNeverSplit()
    {
        Assert.Equal("short", EvalRunner.Clip("short", 100));
        var emoji = new string('a', 99) + "😀😀😀";

        var clipped = EvalRunner.Clip(emoji, 100);

        Assert.DoesNotContain('\uFFFD', clipped);
        Assert.All(clipped.Where(char.IsHighSurrogate), _ => { });
        Assert.True(clipped.Where(char.IsHighSurrogate).Count() == clipped.Where(char.IsLowSurrogate).Count());
    }

    [Fact]
    public void TheExport_CutsALongAnswerAfterMasking_AndSaysHowMuchWasLeftOut()
    {
        var answer = "ana@example.com " + new string('y', 10_000);
        var report = new EvalReport(1, [new EvalCaseResult("A", 1, [new EvalCheck("c", false, "bad")], 0m, null, [answer])], []);
        var run = new EvalRunRecord("r", "t", "u", "Completed", 1, [], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, report);

        var json = EvalReportExporter.ToJson(run);
        var markdown = EvalReportExporter.ToMarkdown(run);

        Assert.DoesNotContain("ana@example.com", json, StringComparison.Ordinal);
        Assert.DoesNotContain("ana@example.com", markdown, StringComparison.Ordinal);
        Assert.Contains("more characters]", json, StringComparison.Ordinal);
        Assert.True(markdown.Length < 6000);
    }
}

public sealed class EvalCancellationTests
{
    [Fact]
    public async Task CancellingAJobWhoseRunNeverEnds_StopsItWithinFiveSeconds_AndASecondCancelIsRefused()
    {
        var store = new InMemoryEvalStore();
        var service = new EvalJobService(TimeProvider.System, store);
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunStarted", run, "DefaultAgent", 1)]);
        var never = new EvalCase("A", "never ends", [new EvalStep("hi")], _ => Task.CompletedTask);
        var job = service.Start("t", "u", [never], driver, new NoEvalJudge(), new EvalRunOptions { Rounds = 1, Concurrency = 1 })!;
        for (var i = 0; i < 200 && driver.StartCalls == 0; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        var cancelledAt = DateTimeOffset.UtcNow;
        Assert.True(service.Cancel("t", job.Id));
        for (var i = 0; i < 500 && job.State == EvalJobState.Running; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(EvalJobState.Cancelled, job.State);
        Assert.True(DateTimeOffset.UtcNow - cancelledAt < TimeSpan.FromSeconds(5));
        Assert.False(service.Cancel("t", job.Id));
        Assert.False(service.Cancel("other", job.Id));
    }
}
