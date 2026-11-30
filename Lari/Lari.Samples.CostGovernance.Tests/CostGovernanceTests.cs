using Lari.AI.Core.Billing.Domain;
using Lari.Samples.Common;
using Lari.Samples.CostGovernance;

namespace Lari.Samples.CostGovernance.Tests;

/// <summary>Runs the whole offline scenario once and asserts the acceptance criteria on what it observed.</summary>
public sealed class CostScenarioFixture : IAsyncLifetime
{
    public CostReport Report { get; private set; } = new();

    public string Output { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        Report = await CostScenario.RunAsync(
            PriceTable.LoadSample(), new SampleConsole([], writer), seedHistory: true, chat: null, TestContext.Current.CancellationToken);
        Output = writer.ToString();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class CostGovernanceTests(CostScenarioFixture fixture) : IClassFixture<CostScenarioFixture>
{
    private CostReport Report => fixture.Report;

    [Fact(Timeout = 120000)]
    public void The_report_totals_equal_the_scripted_usage_priced_at_the_table_prices_to_the_cent()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var expectedCost = Report.ExpectedSessionCost + Report.ExpectedLedgerCost.Values.Sum();
        var expectedTokens = Report.ExpectedSessionTokens + Report.ExpectedLedgerTokens.Values.Sum();

        Assert.Equal(Math.Round(expectedCost, 2), Math.Round(Report.Analytics.TotalCost, 2));
        Assert.Equal(expectedCost, Report.Analytics.TotalCost);
        Assert.Equal(expectedTokens, Report.Analytics.TotalTokens);
        Assert.Equal(30, Report.Analytics.SessionCount);
        Assert.Equal(10, Report.Analytics.DailyBuckets.Count);
        Assert.Equal(["USD"], Report.Analytics.Currencies);
    }

    [Fact(Timeout = 120000)]
    public void A_call_with_no_provider_counts_is_unavailable_with_unknown_cost_and_is_not_added_as_zero()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var row = Assert.Single(Report.Ledger, r => r.UsageUnavailable);
        Assert.Equal(0, row.Tokens);
        Assert.Null(row.Cost);
        var reranking = Assert.Single(Report.Analytics.EmbeddingByPurpose, e => e.Purpose == nameof(EmbeddingUsagePurpose.Reranking));
        Assert.Equal(1, reranking.UnavailableCalls);
        Assert.Equal(Report.ExpectedLedgerTokens[nameof(EmbeddingUsagePurpose.Reranking)], reranking.Tokens);
    }

    [Fact(Timeout = 120000)]
    public void A_chat_completion_in_a_session_counts_once_as_a_ledger_row_and_embeddings_and_supporting_calls_count_beside_it()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(30, Report.Ledger.Count(r => r.Purpose == EmbeddingUsagePurpose.ChatCompletion && r.SessionId is not null));
        // Every table adds up to the total: the chat completions of the sessions plus the rows that sit beside them.
        Assert.Equal(Report.ExpectedSessionTokens + Report.ExpectedLedgerTokens.Values.Sum(), Report.Analytics.ByAgent.Sum(a => a.TotalTokens));
        Assert.Equal(Report.ExpectedSessionCost + Report.ExpectedLedgerCost.Values.Sum(), Report.Analytics.ByAgent.Sum(a => a.TotalCost));
        var beside = Report.Analytics.EmbeddingByPurpose.Sum(e => e.Cost);
        // The by-purpose table is the supporting part: every ledger row that is not a chat completion (the failed run is chat).
        Assert.Equal(Report.ExpectedLedgerCost.Where(pair => pair.Key != nameof(EmbeddingUsagePurpose.ChatCompletion)).Sum(pair => pair.Value), beside);
        Assert.Contains(Report.Analytics.EmbeddingByPurpose, e => e.Purpose == nameof(EmbeddingUsagePurpose.QueryExpansion));
        Assert.Contains(Report.Analytics.EmbeddingByPurpose, e => e.Purpose == nameof(EmbeddingUsagePurpose.RagIngest));
    }

    [Fact(Timeout = 120000)]
    public void The_partial_usage_failed_run_is_flagged_in_the_ledger_and_included_in_the_totals_as_a_lower_bound()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var partial = Assert.Single(Report.Ledger, r => r.IsPartial);
        Assert.Null(partial.SessionId);
        Assert.NotNull(partial.Cost);
        Assert.True(partial.Cost > 0);
        var large = Report.Analytics.ByExecution.Where(e => e.Model == "aurora-large").ToArray();
        // Fifteen sessions plus the standalone failed run, one row per executor, provider, model and agent.
        Assert.Equal(16, large.Sum(e => e.Records));
        Assert.All(large, e => Assert.Equal("lari", e.Executor));
        Assert.Equal(Report.Analytics.ByModel.Single(m => m.ModelId == "aurora-large").TotalTokens, large.Sum(e => e.Tokens));
        Assert.Contains(large, e => e.Tokens >= partial.Tokens);
    }

    [Fact(Timeout = 120000)]
    public void The_budget_emits_an_alert_before_it_is_exceeded_and_a_later_run_is_refused_before_any_model_call()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var crossing = Report.BudgetRuns[^2].ToList();
        Assert.True(crossing.IndexOf("BudgetAlert") >= 0 && crossing.IndexOf("BudgetAlert") < crossing.IndexOf("BudgetExceeded"));
        Assert.Contains("BudgetExceeded", Report.BudgetRuns[^1]);
        Assert.DoesNotContain("RunCompleted", Report.BudgetRuns[^1]);
        Assert.Contains("model calls made by it: 0", fixture.Output, StringComparison.Ordinal);
        Assert.Equal((true, true, true), Report.CurrencyBudget);
    }

    [Fact(Timeout = 120000)]
    public void The_what_if_changes_cost_and_not_tokens()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.True(Report.WhatIf.CostAfter < Report.WhatIf.CostBefore);
        Assert.Equal(Report.WhatIf.TokensBefore, Report.WhatIf.TokensAfter);
        Assert.Equal(Report.ExpectedSessionCost, Report.WhatIf.CostBefore);
    }

    [Fact(Timeout = 120000)]
    public void The_price_table_is_fictional_and_unknown_models_have_no_price()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var table = PriceTable.LoadSample();
        Assert.Equal("fictional", table.Provider);
        Assert.All(table.Models, row => Assert.StartsWith("aurora-", row.Model, StringComparison.Ordinal));
        Assert.Contains("unknown (recorded as unpriced, never as zero)", fixture.Output, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await CostGovernanceApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await CostGovernanceApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_without_the_cost_confirmation_refuses_to_run()
    {
        var writer = new StringWriter();

        var code = await CostGovernanceApp.RunAsync(
            [], writer, new SampleMode(SampleRunMode.Real, CostConfirmed: false), TestContext.Current.CancellationToken);

        Assert.Equal(2, code);
        Assert.Contains(SampleMode.ConfirmCostVariable, writer.ToString(), StringComparison.Ordinal);
    }
}
