using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>A repricing run that fails after it rewrote costs still marks their days dirty; a model's price is resolved once per run.</summary>
public sealed class UsageRepricingFailureTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(2026, 4, 20, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Prices : IPricingService
    {
        public int Lookups { get; private set; }

        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
        {
            Lookups++;
            return Task.FromResult<ModelPricing?>(new ModelPricing(modelId, 10m, 0m, Currency: "USD"));
        }
    }

    /// <summary>The in-memory ledger, whose second batch of cost updates fails.</summary>
    private sealed class FailingSecondBatchLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        private int _updates;

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null,
            DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
            string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int limit, CancellationToken cancellationToken = default)
            => inner.ListPageAsync(tenantId, since, until, after, limit, cancellationToken);

        public ValueTask<int> UpdateCostsAsync(
            string tenantId, IReadOnlyList<UsageCostUpdate> updates, DateTimeOffset repricedAt, CancellationToken cancellationToken = default)
            => ++_updates >= 2
                ? throw new InvalidOperationException("the store is down")
                : inner.UpdateCostsAsync(tenantId, updates, repricedAt, cancellationToken);

        public ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
            => inner.DeleteBeforeAsync(tenantId, before, limit, cancellationToken);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task AddRowsAsync(InMemoryEmbeddingUsageStore ledger, int count)
    {
        for (var index = 0; index < count; index++)
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 100_000, ModuleName: "p", Model: "chat", Cost: 0m, Currency: "USD",
                Timestamp: new DateTimeOffset(2026, 4, 3, 12, 0, 0, TimeSpan.Zero).AddSeconds(index), InputTokens: 100_000, OutputTokens: 0), Ct);
        }
    }

    [Fact]
    public async Task AFailureAfterTheFirstBatchStillMarksTheChangedDaysDirty()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        await AddRowsAsync(inner, 1001);
        var rollups = new InMemoryUsageRollupStore();
        var day = new DateOnly(2026, 4, 3);
        await rollups.ReplaceDayAsync(new UsageRollupDay(Tenant, day, UsageRollupSchema.Current, 1, 0, Now, []), Ct);
        var prices = new Prices();
        var service = new UsageRepricingService(new FailingSecondBatchLedger(inner), null, prices, new DefaultCostCalculator(), rollups, null, new Clock());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.RepriceAsync(Tenant, "admin", day, day, dryRun: false, Ct));

        Assert.False(Assert.Single(await rollups.ListDayStatesAsync(Tenant, day, day, Ct)).IsClean);
    }

    [Fact]
    public async Task APriceIsResolvedOncePerModelNotOncePerRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        await AddRowsAsync(ledger, 50);
        var prices = new Prices();
        var service = new UsageRepricingService(ledger, null, prices, new DefaultCostCalculator(), null, null, new Clock());
        var day = new DateOnly(2026, 4, 3);

        var result = await service.RepriceAsync(Tenant, "admin", day, day, dryRun: false, Ct);

        Assert.Equal(50, result.Changed);
        Assert.Equal(1, prices.Lookups);
    }
}
