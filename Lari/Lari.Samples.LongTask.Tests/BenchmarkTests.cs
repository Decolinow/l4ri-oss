using System.Text.RegularExpressions;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.LongTask.Tests;

public sealed class BenchmarkTests
{
    private sealed class FlatPrices(decimal perMillion) : IPricingProvider
    {
        public string ProviderName => "anthropic";

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(new ModelPricing(modelId, perMillion, perMillion));

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<ModelPricing>>([]);
    }

    // One model for every role of the benchmark, told apart by what it is asked.
    private static ScriptedChatClient Model() => new ScriptedChatClient().WhenRequest(request =>
    {
        var text = string.Join('\n', request.Messages.Select(m => m.Text));
        if (text.Contains("You grade", StringComparison.Ordinal))
        {
            return ScriptStep.Text("""{"passed":true,"reason":"ok"}""");
        }

        if (request.Options?.Tools is { Count: > 0 })
        {
            return ScriptStep.Text("Rejected R-07, R-19, R-33 and R-44.");
        }

        if (text.Contains("Limits: at most", StringComparison.Ordinal))
        {
            var worker = Regex.Match(request.LastUserText, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}").Value;
            return ScriptStep.Text($$"""
                {"title":"Case","tasks":[{"id":"t1","title":"Do it","instructions":"Do the goal.","dependsOn":[],
                 "assignee":{"kind":"agent","agentId":"{{worker}}","role":""},
                 "doneWhen":[{"kind":"rubric","description":"Done","criteria":[{"name":"Result","description":"Complete."}]}],
                 "estimatedUsd":0.5}],"outcome":[]}
                """);
        }

        return ScriptStep.Text("""{"scores":[{"criterion":1,"score":9,"reason":"Meets it."}]}""");
    });

    [Fact(Timeout = 30000)]
    public async Task A_call_that_does_not_fit_the_cap_is_never_sent()
    {
        var model = new ScriptedChatClient().Then(ScriptStep.Text("never"));
        var meter = new SpendMeter(1m);
        using var guard = new SpendGuardClient(model, meter, new FlatPrices(100m), "any", 16_000);

        await Assert.ThrowsAsync<SpendCapExceededException>(
            () => guard.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(model.Requests);
        Assert.True(meter.Refused);
        Assert.Equal(0m, meter.SpentUsd);
    }

    [Fact(Timeout = 30000)]
    public async Task A_finished_call_counts_its_real_cost_in_the_case_and_in_the_total()
    {
        var total = new SpendMeter(1m);
        var meter = new SpendMeter(1m, total);
        using var guard = new SpendGuardClient(new ScriptedChatClient().Then(ScriptStep.Text("ok")), meter, new FlatPrices(1m), "any", 1000);

        await guard.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], cancellationToken: TestContext.Current.CancellationToken);

        Assert.InRange(meter.SpentUsd, 0.000001m, 0.001m);
        Assert.Equal(meter.SpentUsd, total.SpentUsd);
    }

    [Fact(Timeout = 120000)]
    public async Task The_runner_compares_both_arms_on_the_same_case()
    {
        var report = await new BenchmarkRunner(Model(), new FlatPrices(1m)).RunAsync(
            new BenchmarkOptions { MaxCostUsd = 10m, CaseIds = ["record-migration"] }, TestContext.Current.CancellationToken);

        Assert.Null(report.Stopped);
        Assert.Equal([BenchmarkRunner.SingleArm, BenchmarkRunner.PlanArm], report.Rows.Select(r => r.Arm));
        Assert.All(report.Rows, row => Assert.True(row.Success, string.Join("; ", row.Failures)));
        Assert.All(report.Rows, row => Assert.True(row.CostUsd > 0));
        Assert.Equal(report.SpentUsd, report.Rows.Sum(r => r.CostUsd + r.JudgeCostUsd));
        Assert.Equal(2, report.Arms.Count);
    }

    [Fact(Timeout = 120000)]
    public async Task A_cap_too_small_for_one_call_fails_both_arms_without_calling_the_model()
    {
        var model = Model();

        var report = await new BenchmarkRunner(model, new FlatPrices(100m)).RunAsync(
            new BenchmarkOptions { MaxCostUsd = 1m, CaseIds = ["record-migration"] }, TestContext.Current.CancellationToken);

        Assert.Empty(model.Requests);
        Assert.Equal(0m, report.SpentUsd);
        Assert.All(report.Rows, row => Assert.False(row.Success));
    }

    [Theory]
    [InlineData("offline", "--max-cost", "5")]
    [InlineData("real", "--rounds", "1")]
    [InlineData("real", "--max-cost", "0")]
    public async Task The_command_starts_nothing_without_real_mode_and_a_cap(string mode, string flag, string value)
    {
        var code = await BenchmarkCli.RunAsync(
            ["bench", flag, value], TextWriter.Null, SampleMode.Parse(mode, "1"), _ => "key", TestContext.Current.CancellationToken);

        Assert.Equal(BenchmarkCli.NotStarted, code);
    }

    [Fact]
    public void Every_fact_of_a_case_is_in_the_data()
    {
        var data = string.Join('\n', BenchmarkData.Files.Select(f => f.Key + "\n" + f.Value));

        Assert.All(BenchmarkData.Facts, fact =>
        {
            Assert.Contains(PlanBenchmarkSuite.Cases, c => c.Id == fact.Key);
            Assert.All(fact.Value.Ids, id => Assert.Contains(id, data, StringComparison.Ordinal));
        });
    }
}
