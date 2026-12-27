using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;
using Lari.AI.Runtime.Evaluation.Infrastructure;
using Xunit;

namespace Lari.AI.Runtime.Tests.Evaluation;

public sealed class EvalCaseImporterTests
{
    private const string Valid = """
    {"cases":[
      {"id":"CUS-1","description":"answers in Portuguese","steps":["Qual é o prazo de entrega?"],
       "checks":[{"kind":"language_pt"},{"kind":"no_internal_names"},{"kind":"contains","value":"dias"},{"kind":"not_contains","value":"barato"},
                 {"kind":"rubric","name":"polite","rubric":"The answer is polite and short."}]},
      {"id":"CUS-2","steps":["First","Second"],"checks":[{"kind":"delegation","agent":"Sales"}]}
    ]}
    """;

    [Fact]
    public void AValidDefinition_BecomesCases_WithTheStepsAndTheNeededAgents()
    {
        var result = EvalCaseImporter.Parse(Valid);

        Assert.Empty(result.Errors);
        Assert.Equal(["CUS-1", "CUS-2"], result.Cases.Select(c => c.Id));
        Assert.Equal(2, result.Cases[1].Steps.Count);
        Assert.Equal(["Sales"], result.Cases[1].Needs);
        Assert.Null(result.Cases[0].Needs);
        Assert.False(result.Cases[0].UsesFixtureAgent);
    }

    [Fact]
    public async Task TheImportedGraders_ReadTheLastAnswer()
    {
        var driver = new FakeEvalDriver();
        driver.Agents.Add(new("DefaultAgent", true, true));
        driver.Scripts.Add(run => [Ev.Make("RunCompleted", run, "DefaultAgent", 1, new { output = "O prazo é de cinco dias úteis, para você." })]);
        var cases = EvalCaseImporter.Parse(Valid).Cases.Take(1).ToList();

        var report = await new EvalRunner(driver, new NoEvalJudge())
            .RunAsync(cases, new EvalRunOptions { Rounds = 1, Concurrency = 1, PollInterval = TimeSpan.FromMilliseconds(1), RunTimeout = TimeSpan.FromMilliseconds(200) }, TestContext.Current.CancellationToken);

        var checks = report.Results.Single().Checks.ToDictionary(c => c.Name);
        Assert.True(checks["language_pt"].Passed);
        Assert.True(checks["no_internal_names"].Passed);
        Assert.True(checks["contains:dias"].Passed);
        Assert.True(checks["not_contains:barato"].Passed);
        Assert.Null(checks["polite"].Passed);
        Assert.Equal("The answer is polite and short.", checks["polite"].Rubric);
    }

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("""{"cases":[]}""", "at least one case")]
    [InlineData("""{"cases":[{"id":"bad id!","steps":["x"],"checks":[{"kind":"language_pt"}]}]}""", "id")]
    [InlineData("""{"cases":[{"id":"A","steps":[],"checks":[{"kind":"language_pt"}]}]}""", "steps")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[]}]}""", "checks")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[{"kind":"telepathy"}]}]}""", "unknown kind")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[{"kind":"contains"}]}]}""", "value")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[{"kind":"rubric"}]}]}""", "rubric")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[{"kind":"delegation"}]}]}""", "agent")]
    [InlineData("""{"cases":[{"id":"A","steps":["x"],"checks":[{"kind":"language_pt"}]},{"id":"A","steps":["y"],"checks":[{"kind":"language_en"}]}]}""", "duplicate")]
    public void AnInvalidDefinition_IsRefusedWithAReason(string json, string reason)
    {
        var result = EvalCaseImporter.Parse(json);

        Assert.Empty(result.Cases);
        Assert.Contains(result.Errors, e => e.Contains(reason, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheLimits_RefuseTooManyCases_TooLongAMessage_AndAnOversizedDocument()
    {
        var many = "{\"cases\":[" + string.Join(',', Enumerable.Range(0, EvalCaseImporter.MaxCases + 1)
            .Select(i => $"{{\"id\":\"C{i}\",\"steps\":[\"x\"],\"checks\":[{{\"kind\":\"language_en\"}}]}}")) + "]}";
        var longStep = $$"""{"cases":[{"id":"A","steps":["{{new string('x', EvalCaseImporter.MaxStepChars + 1)}}"],"checks":[{"kind":"language_en"}]}]}""";
        var huge = new string(' ', EvalCaseImporter.MaxDocumentChars + 1);

        Assert.Contains(EvalCaseImporter.Parse(many).Errors, e => e.Contains("at most", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(EvalCaseImporter.Parse(longStep).Errors, e => e.Contains("steps", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(EvalCaseImporter.Parse(huge).Errors, e => e.Contains("too large", StringComparison.OrdinalIgnoreCase));
    }
}
