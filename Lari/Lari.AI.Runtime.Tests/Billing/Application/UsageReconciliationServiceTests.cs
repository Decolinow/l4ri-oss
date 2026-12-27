using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class UsageReconciliationServiceTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheGroupsAddUpToTheUsageReportAndChildRunsCountUnderTheRoot()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var media = new InMemoryGenerationUsageStore();
        var root = Guid.NewGuid();
        await ledger.RecordAsync(Row(0.10m, runId: root.ToString("D")), token);
        await ledger.RecordAsync(Row(0.02m, runId: Guid.NewGuid().ToString("D"), rootRunId: root.ToString("N")), token);
        await ledger.RecordAsync(Row(0.53m), token);
        await ledger.RecordAsync(Row(0.01m, EmbeddingUsagePurpose.MemorySearch), token);
        await ledger.RecordAsync(Row(0.03m, EmbeddingUsagePurpose.RagIngest), token);
        await ledger.RecordAsync(Row(0.04m, EmbeddingUsagePurpose.Chunking), token);
        await ledger.RecordAsync(Row(0.05m, EmbeddingUsagePurpose.Guardrail), token);
        await ledger.RecordAsync(Row(null), token);
        await media.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), "tenant-a", new GenerationUsageLineItem("image", "openai", 1m, 0.60m, 0.60m), Timestamp: At), token);
        var from = At.AddHours(-1);
        var to = At.AddHours(1);

        var report = await new UsageReconciliationService(ledger, media).GetReportAsync("tenant-a", from, to, token);
        var analytics = await new UsageAnalyticsService(new InMemoryChatStore(), ledger, media).GetReportAsync("tenant-a", from, to, token);

        var usd = Assert.Single(report.Currencies);
        Assert.Equal(0.12m, usd.Runs);
        Assert.Equal(new UsageCostWithoutRun(0.53m, 0.01m, 0.03m, 0.04m, 0.05m), usd.NoRun);
        Assert.Equal(0.60m, usd.Generation);
        Assert.Equal(analytics.TotalCost, usd.Total);
        Assert.Equal(usd.Runs + usd.NoRun.Total + usd.Generation, usd.Total);
        Assert.Equal((1, 1L), (report.RunsCount, report.Unpriced));
        Assert.False(report.Truncated);
    }

    [Fact]
    public async Task CurrenciesAreNeverAddedTogether()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var media = new InMemoryGenerationUsageStore();
        await ledger.RecordAsync(Row(0.10m), token);
        await ledger.RecordAsync(Row(2m, currency: "BRL"), token);
        await media.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), "tenant-a", new GenerationUsageLineItem("image", "openai", 1m, 3m, 3m, "BRL"), Timestamp: At), token);

        var report = await new UsageReconciliationService(ledger, media).GetReportAsync("tenant-a", At.AddHours(-1), At, token);

        Assert.Equal(new[] { ("BRL", 5m), ("USD", 0.10m) }, report.Currencies.Select(item => (item.Currency, item.Total)));
    }

    private static EmbeddingUsageRecord Row(
        decimal? cost,
        EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion,
        string? runId = null,
        string? rootRunId = null,
        string currency = "USD")
        => new(Guid.NewGuid(), "tenant-a", purpose, 10, RunId: runId, Cost: cost, Currency: currency, Timestamp: At, RootRunId: rootRunId);
}
