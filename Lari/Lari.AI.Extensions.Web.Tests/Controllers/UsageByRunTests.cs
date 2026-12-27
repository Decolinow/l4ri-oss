using Lari.AI.Core.Billing.Domain;
using Lari.AI.Extensions.Web.Usage;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class UsageByRunTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RunsModelAndMediaAndWhatHasNoRunAddUpToTheTotal()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var media = new InMemoryGenerationUsageStore();
        var run = Guid.NewGuid();
        await ledger.RecordAsync(Row(run.ToString("D"), 0.10m), token);
        await ledger.RecordAsync(Row(Guid.NewGuid().ToString("D"), 0.02m), token);
        await ledger.RecordAsync(Row(null, 0.53m), token);
        await media.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), "tenant-a", new GenerationUsageLineItem("image", "openai", 1m, 0.04m, 0.04m), Timestamp: At, RunId: run.ToString("N")), token);

        var report = await UsageByRun.BuildAsync(ledger, media, "tenant-a", At.AddHours(-1), At.AddHours(1), 1, 1000, token);

        var first = Assert.Single(report.Runs);
        Assert.Equal((run.ToString("D"), 0.10m, 0.04m), (first.RunId, first.ModelCost, first.MediaCost));
        Assert.Equal(0.02m, report.OtherRuns.Cost);
        Assert.Equal(0.53m, report.WithoutRun.Cost);
        Assert.Equal(0.69m, report.TotalCost);
        Assert.False(report.Truncated);
    }

    [Fact]
    public async Task ACostInAnotherCurrencyIsKeptApartAndNotAddedToTheTotal()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var media = new InMemoryGenerationUsageStore();
        var run = Guid.NewGuid().ToString("D");
        await ledger.RecordAsync(Row(run, 0.10m), token);
        await ledger.RecordAsync(Row(run, 2m, "BRL"), token);
        await media.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), "tenant-a", new GenerationUsageLineItem("image", "openai", 1m, 3m, 3m, "BRL"), Timestamp: At, RunId: run), token);

        var report = await UsageByRun.BuildAsync(ledger, media, "tenant-a", At.AddHours(-1), At.AddHours(1), 10, 1000, token);

        Assert.Equal(("USD", 0.10m), (report.Currency, report.TotalCost));
        Assert.Equal(0.10m, Assert.Single(report.Runs).Cost);
        var other = Assert.Single(report.OtherCurrencies);
        Assert.Equal(("BRL", 2m, 3m), (other.Currency, other.ModelCost, other.MediaCost));
    }

    private static EmbeddingUsageRecord Row(string? runId, decimal cost, string currency = "USD")
        => new(Guid.NewGuid(), "tenant-a", EmbeddingUsagePurpose.ChatCompletion, 10, RunId: runId, Cost: cost, Currency: currency, Timestamp: At);
}
