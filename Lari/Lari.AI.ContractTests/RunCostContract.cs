using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// What <see cref="IEmbeddingUsageStore.SumCostByRunAsync"/> must answer for the run history, whatever the store: the priced rows of each run
/// summed per currency, only inside the time window, only for the tenant and the runs asked for, and whether any of them was estimated.
/// MongoDB and PostgreSQL run the same contract in the persistence integration tests (Docker).
/// </summary>
public static class RunCostContract
{
    public static async Task SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindowAsync(IEmbeddingUsageStore store)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var run = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString();
        EmbeddingUsageRecord Row(string tenantId, string? runId, decimal? cost, string? currency = "USD", bool estimated = false, double minutes = 0)
            => new(Guid.NewGuid(), tenantId, EmbeddingUsagePurpose.ChatCompletion, 10, RunId: runId, Cost: cost, Currency: currency, Timestamp: at.AddMinutes(minutes), IsEstimated: estimated);

        await store.RecordAsync(Row(tenant, run, 0.25m), ct);
        await store.RecordAsync(Row(tenant, run, 0.5m, estimated: true), ct);
        await store.RecordAsync(Row(tenant, run, null), ct);                       // unpriced: adds nothing
        await store.RecordAsync(Row(tenant, run, 1m, "EUR"), ct);                  // another currency: its own entry
        await store.RecordAsync(Row(tenant, run, 9m, minutes: 600), ct);           // after the window
        await store.RecordAsync(Row(tenant, run, 8m, minutes: -600), ct);          // before the window
        await store.RecordAsync(Row($"other-{tenant}", run, 7m), ct);              // another tenant
        await store.RecordAsync(Row(tenant, other, 3m), ct);                       // a run that was not asked for
        await store.RecordAsync(Row(tenant, null, 5m), ct);                        // a row of no run

        var sums = await store.SumCostByRunAsync(tenant, [run, "no-such-run"], at.AddMinutes(-1), at.AddMinutes(5), ct);

        Assert.Equal(2, sums.Count);
        var usd = Assert.Single(sums, sum => sum.Currency == "USD");
        Assert.Equal(run, usd.RunId);
        Assert.Equal(0.75m, usd.Cost);
        Assert.True(usd.Estimated);
        var eur = Assert.Single(sums, sum => sum.Currency == "EUR");
        Assert.Equal((run, 1m, false), (eur.RunId, eur.Cost, eur.Estimated));
        Assert.Empty(await store.SumCostByRunAsync(tenant, [], at.AddMinutes(-1), at.AddMinutes(5), ct));
        Assert.Empty(await store.SumCostByRunAsync(tenant, [other], at.AddMinutes(10), at.AddMinutes(20), ct));
    }
}

public sealed class InMemoryRunCostContractTests
{
    [Fact]
    public Task SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindow()
        => RunCostContract.SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindowAsync(new InMemoryEmbeddingUsageStore());
}
