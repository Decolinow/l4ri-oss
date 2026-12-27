using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class UsageRepricingEffectiveDatesTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DatedPrices : IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
        {
            var old = new ModelPricing("chat", 10m, 0m, EffectiveFrom: new DateOnly(2026, 1, 1));
            var current = new ModelPricing("chat", 20m, 0m, EffectiveFrom: new DateOnly(2026, 4, 10), EarlierPrices: [old]);
            return Task.FromResult<ModelPricing?>(current);
        }
    }

    private sealed class MediaPrice(decimal perSecond) : IMediaCostService
    {
        public Task<MediaCostResult> CostAsync(
            string kind, string providerName, string? modelId, MediaUsageMeasure measure, CancellationToken cancellationToken = default)
        {
            var seconds = measure.Seconds ?? 0m;
            var item = new GenerationUsageLineItem($"{kind}:per_second", providerName, seconds, perSecond, seconds * perSecond);
            return Task.FromResult(MediaCostResult.Priced(new MediaCost([item], "USD", "test")));
        }
    }

    private static EmbeddingUsageRecord Row(int day, decimal cost)
        => new(Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 1_000_000, ModuleName: "p", Model: "chat", Cost: cost,
            Timestamp: new DateTimeOffset(2026, 4, day, 12, 0, 0, TimeSpan.Zero), InputTokens: 1_000_000, OutputTokens: 0);

    [Fact]
    public async Task APriceEffectiveFromTheTenthLeavesTheRowsOfTheFifthAlone_AndTheDryRunShowsTheMoney()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var early = Row(5, 10m);
        var late = Row(12, 1m);
        await ledger.RecordAsync(early, Ct);
        await ledger.RecordAsync(late, Ct);
        var service = new UsageRepricingService(ledger, null, new DatedPrices(), new DefaultCostCalculator());

        var dry = await service.RepriceAsync(Tenant, "admin", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), dryRun: true, Ct);

        Assert.Equal(1, dry.Changed);
        Assert.Equal(1m, dry.CostBefore);
        Assert.Equal(20m, dry.CostAfter);
        var delta = Assert.Single(dry.ByModel!);
        Assert.Equal(("p", "chat", 1L), (delta.Provider, delta.Model, delta.Rows));

        await service.RepriceAsync(Tenant, "admin", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), dryRun: false, Ct);

        var rows = await ledger.ListAsync(Tenant, limit: 10, cancellationToken: Ct);
        Assert.Equal(10m, rows.Single(row => row.Id == early.Id).Cost);
        Assert.Equal(20m, rows.Single(row => row.Id == late.Id).Cost);
    }

    [Fact]
    public async Task ANewTokenPriceKeepsTheServerToolCostOfTheRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var row = Row(12, 1m) with { ServerToolCost = 0.5m };
        await ledger.RecordAsync(row, Ct);
        var service = new UsageRepricingService(ledger, null, new DatedPrices(), new DefaultCostCalculator());

        await service.RepriceAsync(Tenant, "admin", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), dryRun: false, Ct);

        Assert.Equal(20.5m, Assert.Single(await ledger.ListAsync(Tenant, limit: 10, cancellationToken: Ct)).Cost);
    }

    [Fact]
    public async Task AGenerationRowStoredWithoutAPriceGetsOneAfterThePriceExists()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var generation = new InMemoryGenerationUsageStore();
        var unpriced = GenerationUsageRecord.ForUnpriced(
            Guid.NewGuid(), Tenant, "video", "runway", "gen4", "No price is known", timestamp: new DateTimeOffset(2026, 4, 12, 9, 0, 0, TimeSpan.Zero),
            idempotencyKey: "job-1#unpriced", measure: new MediaUsageMeasure(Seconds: 5m));
        var withoutMeasure = GenerationUsageRecord.ForUnpriced(
            Guid.NewGuid(), Tenant, "video", "runway", "gen4", "No price is known", timestamp: new DateTimeOffset(2026, 4, 12, 9, 0, 0, TimeSpan.Zero),
            idempotencyKey: "job-2#unpriced");
        await generation.RecordAsync(unpriced, Ct);
        await generation.RecordAsync(withoutMeasure, Ct);
        var service = new UsageRepricingService(ledger, null, null, null, generation: generation, media: new MediaPrice(0.5m));

        var dry = await service.RepriceAsync(Tenant, "admin", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), dryRun: true, Ct);
        Assert.Equal(1, dry.GenerationPriced);
        Assert.Equal(2, (await generation.ListAsync(Tenant, cancellationToken: Ct)).Count(row => row.Unpriced));

        var result = await service.RepriceAsync(Tenant, "admin", new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30), dryRun: false, Ct);

        Assert.Equal(1, result.GenerationPriced);
        var rows = await generation.ListAsync(Tenant, cancellationToken: Ct);
        var priced = Assert.Single(rows, row => !row.Unpriced);
        Assert.Equal(2.5m, priced.Cost);
        Assert.Equal("job-1#per_second", priced.IdempotencyKey);
        Assert.Single(rows, row => row.Unpriced && row.Id == withoutMeasure.Id);
        Assert.DoesNotContain(rows, row => row.Id == unpriced.Id);
    }
}
