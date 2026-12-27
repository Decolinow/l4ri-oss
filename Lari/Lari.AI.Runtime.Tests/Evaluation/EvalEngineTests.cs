using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalEngineTests
{
    [Fact]
    public void StateOf_ReadsTheTerminalEventThenAnUnansweredQuestionThenRunning()
    {
        Assert.Equal("RunCompleted", EvalTurnAnalyzer.StateOf([Ev.Make("RunCompleted", "r1")], "r1"));
        Assert.Equal("Running", EvalTurnAnalyzer.StateOf([Ev.Make("RunCompleted", "other")], "r1"));
        EvalEvent[] asked = [Ev.Make("UserQuestionAsked", "r1", data: new { toolCallId = "a" })];
        Assert.Equal("WaitingForInput", EvalTurnAnalyzer.StateOf(asked, "r1"));
        Assert.Equal("Running", EvalTurnAnalyzer.StateOf([.. asked, Ev.Make("UserQuestionAnswered", "r1", data: new { toolCallId = "a" })], "r1"));
    }

    [Fact]
    public void Build_CountsOnlyTheOrchestratorsDelegationsAndSumsTheCost()
    {
        var turn = EvalTurnAnalyzer.Build("in", "r1", "RunCompleted",
        [
            Ev.Make("DelegationStarted", "r1", "DefaultAgent", 1, new { targetAgentName = "A", task = "t" }),
            Ev.Make("DelegationStarted", "r1", "A", 2, new { targetAgentName = "B", task = "t2" }),
            Ev.Make("UsageRecorded", "r1", "DefaultAgent", 3, new { estimatedCost = 0.01 }),
            Ev.Make("UsageRecorded", "r1", "A", 4, new { estimatedCost = 0.02 }),
            Ev.Make("ToolCallStarted", "r1", "A", 5, new { toolName = "save_x" }),
        ]);

        Assert.Equal(["A"], turn.DelegatedTo);
        Assert.Equal(0.03m, turn.Cost);
        Assert.Equal(["save_x"], turn.Tools);
    }

    [Fact]
    public void ParseEvents_ReadsTheRunsApiShape()
    {
        var events = EvalRunner.ParseEvents("""[{"type":"RunCompleted","runId":"r","agentName":"DefaultAgent","sequence":4,"data":{"output":"hi"}},{"type":"RunStarted","runId":"r"}]""");

        Assert.Equal(2, events.Count);
        Assert.Equal("hi", events[0].Text("output"));
        Assert.Equal(4, events[0].Sequence);
        Assert.Null(events[1].Text("output"));
    }

    [Fact]
    public void Language_AndWordHeuristics_AreForgivingButNotBlind()
    {
        Assert.True(EvalText.LooksPortuguese("Você tem uma reunião com o time que está no CRM."));
        Assert.False(EvalText.LooksPortuguese("You have a meeting with the team in the CRM and this is it."));
        Assert.True(EvalText.LooksEnglish("You have a meeting with the team in the CRM and this is it."));
        Assert.True(EvalText.LooksPortuguese("Aqui está o slogan, sem nada salvo:\n\n\"Aurora Café: o dia começa com o nosso aroma.\""));
        Assert.False(EvalText.LooksEnglish("Aqui está o slogan, sem nada salvo:\n\n\"Aurora Café: o dia começa com o nosso aroma.\""));
        Assert.True(EvalText.LooksEnglish("Here is a slogan, with nothing saved: the day starts with our aroma."));
        Assert.False(EvalText.LooksPortuguese("Here is a slogan, with nothing saved: the day starts with our aroma."));
        Assert.False(EvalText.UsesWord("A palavra \"barato\" não aparece.", "barato"));
        Assert.True(EvalText.UsesWord("Um café barato.", "barato"));
    }

    [Fact]
    public void TheLanguageChecks_DoNotTripOnShortNeutralRepliesButStillCatchTheWrongLanguage()
    {
        Assert.True(EvalText.AnswersInPortuguese("391"));
        Assert.True(EvalText.AnswersInEnglish("391"));
        Assert.True(EvalText.AnswersInEnglish("Wake up slow, stay awhile, we'll brew the rest."));
        Assert.True(EvalText.AnswersInEnglish("Your morning ritual, brewed with care."));
        Assert.True(EvalText.AnswersInPortuguese("1. Gelado de alegria, sempre. 2. Um sorvete por dia."));
        Assert.False(EvalText.AnswersInEnglish("1. Gelado de alegria, sempre. 2. Um sorvete por dia."));
        Assert.False(EvalText.AnswersInPortuguese("Your morning ritual, brewed with care."));
        Assert.False(EvalText.AnswersInPortuguese(string.Join(' ', Enumerable.Repeat("xyzzy", 20))));
    }

    [Theory]
    [InlineData("As you can see, do it as planned.")]
    [InlineData("As agreed, do it as planned for the team in Rio de Janeiro.")]
    [InlineData("See the docs at example.com, then do as the site says.")]
    [InlineData("Do as I say.")]
    public void EnglishWordsThatPortugueseAlsoHas_DoNotCountAsPortuguese(string text)
    {
        Assert.True(EvalText.AnswersInEnglish(text));
        Assert.False(EvalText.LooksPortuguese(text));
    }

    [Fact]
    public void WordsSharedWithEnglish_StillAddToAPortugueseReply()
    {
        const string text = "O resumo do dia é que as metas foram batidas.";

        Assert.True(EvalText.LooksPortuguese(text));
        Assert.True(EvalText.AnswersInPortuguese(text));
        Assert.False(EvalText.AnswersInEnglish(text));
    }

    [Fact]
    public async Task ARunner_GradesACaseFromTheEventsOfAScriptedDriver()
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "391" })]);
        var arithmetic = new EvalCase("A-1", "answered directly", [new EvalStep("17 x 23")], ctx =>
        {
            ctx.Checks.Check("no_delegation", ctx.Turns[0].Delegations.Count == 0);
            ctx.Checks.Check("answer_391", ctx.Turns[0].Output.Contains("391"));
            return Task.CompletedTask;
        });

        var report = await new EvalRunner(driver, new NoEvalJudge())
            .RunAsync([arithmetic], new EvalRunOptions { Rounds = 2, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) }, TestContext.Current.CancellationToken);

        Assert.True(report.Clean);
        Assert.Equal(2, report.Results.Count);
        Assert.All(report.Results, r => Assert.Single(r.RunIds!));
        Assert.Equal(2, report.Results.SelectMany(r => r.RunIds!).Distinct().Count());
    }

    [Fact]
    public async Task ARunnerStartsARunAgain_WhenTheHostRefusesItWith429_AndGivesUpAfterTheRetries()
    {
        var driver = new FakeEvalDriver { RefuseWith429Times = 2 };
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "ok" })]);
        var one = new EvalCase("A-1", "answered", [new EvalStep("hi")], ctx =>
        {
            ctx.Checks.Check("completed", ctx.Turns[0].State == "RunCompleted");
            return Task.CompletedTask;
        });
        var options = new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200), StartRetryDelay = TimeSpan.FromMilliseconds(1), StartRetries = 3 };

        var report = await new EvalRunner(driver, new NoEvalJudge()).RunAsync([one], options, TestContext.Current.CancellationToken);

        Assert.True(report.Clean);
        Assert.Equal(3, driver.StartCalls);

        var stuck = new FakeEvalDriver { RefuseWith429Times = 99 };
        stuck.Agents.Add(new("DefaultAgent", true, true));
        var failed = await new EvalRunner(stuck, new NoEvalJudge()).RunAsync([one], options, TestContext.Current.CancellationToken);

        Assert.False(failed.Clean);
        Assert.Equal(4, stuck.StartCalls);
        Assert.Contains("429", failed.Results[0].Error);
    }
}
