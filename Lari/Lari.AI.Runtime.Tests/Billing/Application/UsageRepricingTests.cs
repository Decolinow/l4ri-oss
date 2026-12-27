using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The administrator's repricing of the token rows: only changed rows are rewritten, a row with no price keeps its cost, a dry run writes
/// nothing, the changed days are marked dirty, the action is audited, and an interval before the purge watermark or over 92 days is refused.
/// </summary>
public sealed class UsageRepricingTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(2026, 4, 20, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateOnly D(int day) => new(2026, 4, day);

    private sealed class Prices : IEmbeddingPricingService, IPricingService
    {
        public decimal EmbedPer1M { get; set; } = 0.5m;

        public decimal ChatInputPer1M { get; set; } = 10m;

        Task<EmbeddingPricing?> IEmbeddingPricingService.GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken)
            => Task.FromResult<EmbeddingPricing?>(modelId == "embed" ? new EmbeddingPricing(provider, modelId, EmbedPer1M, "EUR") : null);

        Task<ModelPricing?> IPricingService.GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken)
            => Task.FromResult<ModelPricing?>(modelId == "chat" ? new ModelPricing(modelId, ChatInputPer1M, 0m, Currency: "USD") : null);
    }

    private sealed class World
    {
        public InMemoryEmbeddingUsageStore Ledger { get; } = new();
        public InMemoryUsageRollupStore Rollups { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public Prices Prices { get; } = new();

        public UsageRepricingService Service()
            => new(Ledger, Prices, Prices, new DefaultCostCalculator(), Rollups, Audit, new Clock());

        public async Task<EmbeddingUsageRecord> AddAsync(
            int day, EmbeddingUsagePurpose purpose, string model, int tokens, decimal? cost, string currency = "USD", bool unavailable = false)
        {
            var row = new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, purpose, tokens, ModuleName: "p", Model: model, Cost: cost, Currency: currency,
                Timestamp: new DateTimeOffset(2026, 4, day, 12, 0, 0, TimeSpan.Zero), InputTokens: tokens, OutputTokens: 0, UsageUnavailable: unavailable);
            await Ledger.RecordAsync(row, Ct);
            return row;
        }

        public async Task<EmbeddingUsageRecord> ReadAsync(Guid id)
            => (await Ledger.ListAsync(Tenant, limit: 100, cancellationToken: Ct)).Single(row => row.Id == id);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task OnlyChangedRowsAreRewritten_WithTheNewCostCurrencyAndRepricedAt()
    {
        var world = new World();
        var chat = await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m); // priced 10 now
        var sameChat = await world.AddAsync(3, EmbeddingUsagePurpose.Reranking, "chat", 100_000, cost: 1m); // 10 x 0.1 = 1: unchanged
        var embed = await world.AddAsync(4, EmbeddingUsagePurpose.RagIngest, "embed", 2_000_000, cost: 9m); // 0.5 x 2 = 1 EUR
        var outside = await world.AddAsync(20, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m);

        var result = await world.Service().RepriceAsync(Tenant, "admin", D(3), D(5), dryRun: false, Ct);

        Assert.Equal(UsageRepriceOutcome.Done, result.Outcome);
        Assert.Equal((3L, 2L, 0L, 0L, 2), (result.Rows, result.Changed, result.Skipped, result.Unavailable, result.DaysMarked));
        var changedChat = await world.ReadAsync(chat.Id);
        Assert.Equal((10m, "USD", (DateTimeOffset?)Now), (changedChat.Cost, changedChat.Currency, changedChat.RepricedAt));
        var changedEmbed = await world.ReadAsync(embed.Id);
        Assert.Equal((1m, "EUR"), (changedEmbed.Cost, changedEmbed.Currency));
        Assert.Null((await world.ReadAsync(sameChat.Id)).RepricedAt);
        Assert.Equal((1m, (DateTimeOffset?)null), ((await world.ReadAsync(outside.Id)).Cost, (await world.ReadAsync(outside.Id)).RepricedAt));
    }

    [Fact]
    public async Task ARowWithNoPriceKeepsItsCost_AndUnavailableAndUnpricedGenerationRowsAreNotTouched()
    {
        var world = new World();
        var unknown = await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "mystery", 500, cost: 2.5m);
        var none = await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "mystery", 500, cost: null);
        var gone = await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 0, cost: null, unavailable: true);
        var generation = await world.AddAsync(3, EmbeddingUsagePurpose.GenerationUnpriced, "flux", 0, cost: null);

        var result = await world.Service().RepriceAsync(Tenant, "admin", D(3), D(3), dryRun: false, Ct);

        Assert.Equal((4L, 0L, 3L, 1L, 0), (result.Rows, result.Changed, result.Skipped, result.Unavailable, result.DaysMarked));
        Assert.Equal(2.5m, (await world.ReadAsync(unknown.Id)).Cost);
        Assert.Null((await world.ReadAsync(none.Id)).Cost);
        Assert.Null((await world.ReadAsync(gone.Id)).Cost);
        Assert.Null((await world.ReadAsync(generation.Id)).RepricedAt);
        // A real (not dry) run is audited even when nothing changed: it is an administrator action.
        using var detail = JsonDocument.Parse(Assert.Single(await world.Audit.ListAsync(Tenant, null, 10, Ct)).Detail);
        Assert.Equal((4, 0), (detail.RootElement.GetProperty("rows").GetInt32(), detail.RootElement.GetProperty("changed").GetInt32()));
    }

    [Fact]
    public async Task ADryRunCountsAndWritesNothing()
    {
        var world = new World();
        var row = await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m);
        await world.Rollups.ReplaceDayAsync(new UsageRollupDay(Tenant, D(3), UsageRollupSchema.Current, 1, 0, Now, []), Ct);

        var result = await world.Service().RepriceAsync(Tenant, "admin", D(1), D(5), dryRun: true, Ct);

        Assert.True(result.DryRun);
        Assert.Equal((1L, 1L, 1), (result.Rows, result.Changed, result.DaysMarked));
        Assert.Equal(1m, (await world.ReadAsync(row.Id)).Cost);
        Assert.True(Assert.Single(await world.Rollups.ListDayStatesAsync(Tenant, D(1), D(30), Ct)).IsClean);
        Assert.Empty(await world.Audit.ListAsync(Tenant, null, 10, Ct));
    }

    [Fact]
    public async Task TheChangedDaysAreMarkedDirty_AndTheActionIsAudited()
    {
        var world = new World();
        await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m);
        await world.AddAsync(5, EmbeddingUsagePurpose.ChatCompletion, "chat", 100_000, cost: 1m); // unchanged
        foreach (var day in new[] { 3, 5 }) await world.Rollups.ReplaceDayAsync(new UsageRollupDay(Tenant, D(day), UsageRollupSchema.Current, 1, 0, Now, []), Ct);

        await world.Service().RepriceAsync(Tenant, "admin-1", D(1), D(9), dryRun: false, Ct);

        var states = await world.Rollups.ListDayStatesAsync(Tenant, D(1), D(30), Ct);
        Assert.Equal([D(3)], states.Where(state => state.Dirty).Select(state => state.Day).ToArray());
        var entry = Assert.Single(await world.Audit.ListAsync(Tenant, null, 10, Ct));
        Assert.Equal((SecurityAuditAction.UsageRepriced, "usage-reprice", "admin-1", Now), (entry.Action, entry.Identifier, entry.UserId, entry.Timestamp));
        using var detail = JsonDocument.Parse(entry.Detail);
        Assert.Equal("2026-04-01", detail.RootElement.GetProperty("since").GetString());
        Assert.Equal("2026-04-09", detail.RootElement.GetProperty("until").GetString());
        Assert.Equal((2, 1, 1), (detail.RootElement.GetProperty("rows").GetInt32(), detail.RootElement.GetProperty("changed").GetInt32(), detail.RootElement.GetProperty("days").GetInt32()));
        // The cost the row had before is not kept in the row any more, so the entry keeps the money before and after, per currency.
        var total = Assert.Single(detail.RootElement.GetProperty("totals").EnumerateArray());
        Assert.Equal(("USD", 1m, 10m), (total.GetProperty("currency").GetString(), total.GetProperty("costBefore").GetDecimal(), total.GetProperty("costAfter").GetDecimal()));
    }

    [Fact]
    public async Task TheChangedDaysAreInvalidatedForTheExport_AndADryRunLeavesTheExportAlone()
    {
        var world = new World();
        var export = new InMemoryUsageExportStateStore();
        await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m); // changes
        await world.AddAsync(5, EmbeddingUsagePurpose.ChatCompletion, "chat", 100_000, cost: 1m); // unchanged
        foreach (var day in new[] { 3, 5 })
        {
            foreach (var dataset in Enum.GetValues<UsageExportDataset>())
            {
                await export.SaveDayAsync(new UsageExportDayState(Tenant, D(day), dataset, 1, 1, 1, Now, null, UsageExportSchema.Current), Ct);
            }
        }

        var service = new UsageRepricingService(world.Ledger, world.Prices, world.Prices, new DefaultCostCalculator(), world.Rollups, world.Audit, new Clock(), export);

        await service.RepriceAsync(Tenant, "admin", D(1), D(9), dryRun: true, Ct);
        Assert.Equal(6, (await export.ListDaysAsync(Tenant, D(1), D(30), Ct)).Count);

        await service.RepriceAsync(Tenant, "admin", D(1), D(9), dryRun: false, Ct);
        var left = await export.ListDaysAsync(Tenant, D(1), D(30), Ct);
        Assert.Equal([D(5), D(5), D(5)], left.Select(state => state.Day).ToArray());
    }

    [Fact]
    public async Task AnIntervalOver92DaysIsRefused_AndSoIsOneBeforeThePurgeWatermark()
    {
        var world = new World();
        await world.Rollups.SaveTenantStateAsync(new UsageRollupTenantState(Tenant, null, null, D(10), default), Ct);

        var tooLong = await world.Service().RepriceAsync(Tenant, "a", D(1), D(1).AddDays(92), dryRun: false, Ct);
        var inverted = await world.Service().RepriceAsync(Tenant, "a", D(9), D(2), dryRun: false, Ct);
        var purged = await world.Service().RepriceAsync(Tenant, "a", D(9), D(12), dryRun: false, Ct);
        var allowed = await world.Service().RepriceAsync(Tenant, "a", D(10), D(10).AddDays(91), dryRun: true, Ct);

        Assert.Equal(UsageRepriceOutcome.IntervalTooLong, tooLong.Outcome);
        Assert.Equal(UsageRepriceOutcome.IntervalTooLong, inverted.Outcome);
        Assert.Equal(UsageRepriceOutcome.BeforeRawPurge, purged.Outcome);
        Assert.Contains("2026-04-10", purged.Message);
        Assert.Equal(UsageRepriceOutcome.Done, allowed.Outcome);
    }

    [Fact]
    public async Task MoreRowsThanOnePageAreRepricedAndEveryChangedRowIsRewrittenOnce()
    {
        var world = new World();
        for (var i = 0; i < 2_300; i++) await world.AddAsync(3, EmbeddingUsagePurpose.ChatCompletion, "chat", 1_000_000, cost: 1m);

        var result = await world.Service().RepriceAsync(Tenant, "admin", D(3), D(3), dryRun: false, Ct);

        Assert.Equal((2_300L, 2_300L), (result.Rows, result.Changed));
        Assert.All(await world.Ledger.ListAsync(Tenant, limit: 5000, cancellationToken: Ct), row => Assert.Equal(10m, row.Cost));
    }

    [Fact]
    public async Task WithoutALedgerStoreTheActionIsRefused()
    {
        var result = await new UsageRepricingService(null, null, null, null).RepriceAsync(Tenant, "a", D(1), D(2), dryRun: false, Ct);

        Assert.Equal(UsageRepriceOutcome.NoStore, result.Outcome);
    }
}
