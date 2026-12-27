using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class PricingModelAliasOverrideTests
{
    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "m1", "displayName": "M1", "kind": "chat", "status": "verified", "aliases": ["dep"],
              "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 2 } }
          ]
        }
        """)]);

    private static EmbeddingPricingOverride Override(string model, decimal input)
        => new(Guid.NewGuid(), "acme", model, input, "USD", DateTimeOffset.UtcNow, "admin",
            PricingKinds.Chat, null, new Dictionary<string, decimal>
            {
                [PricingUnits.Per1MInputTokens] = input,
                [PricingUnits.Per1MOutputTokens] = input
            });

    [Fact]
    public async Task AnOverrideOfTheEntryAppliesToItsAliasUnlessOneNamesTheAlias()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        var service = new PricingService([], catalog: Catalog(), overrides: store);
        await store.UpsertAsync(Override("m1", 10m), ct);

        Assert.Equal(10m, (await service.GetPricingAsync("acme", "dep", ct))!.PricePer1MInput);
        Assert.Equal(10m, (await service.ResolveManyAsync("acme", ["dep"], ct))["dep"]!.Pricing.PricePer1MInput);
        Assert.Equal(10m, (await service.ResolveUnitPricesAsync("acme", "dep", ct))!.Prices[PricingUnits.Per1MInputTokens]);

        await store.UpsertAsync(Override("dep", 20m), ct);

        Assert.Equal(20m, (await service.GetPricingAsync("acme", "dep", ct))!.PricePer1MInput);
        Assert.Equal(10m, (await service.GetPricingAsync("acme", "m1", ct))!.PricePer1MInput);
    }

    [Fact]
    public async Task ALedgerRowRecordsTheEntryThatPricedTheCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var recorder = new DefaultModelCallUsageRecorder(
            UsageLedgerWriter.Over(ledger), new PricingService([], catalog: Catalog()), new DefaultCostCalculator());

        using (ModelCallUsageScope.Begin(new ModelCallAttribution("t")))
        {
            var usage = new Microsoft.Extensions.AI.UsageDetails { InputTokenCount = 10, OutputTokenCount = 1 };
            await recorder.RecordAsync(EmbeddingUsagePurpose.EntityExtraction, "acme", "dep", usage, ct);
            await recorder.RecordAsync(EmbeddingUsagePurpose.EntityExtraction, "acme", "unknown", usage, ct);
        }

        var rows = await ledger.ListAsync("t", cancellationToken: ct);
        Assert.Equal("m1", Assert.Single(rows, row => row.Model == "dep").PricedModel);
        Assert.Null(Assert.Single(rows, row => row.Model == "unknown").PricedModel);
    }

    [Fact]
    public async Task AnEmbeddingOverrideOfTheEntryAppliesToItsAlias()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryEmbeddingPricingOverrideStore();
        await store.UpsertAsync(Override("m1", 10m), ct);
        var service = new PersistedEmbeddingPricingService(new DefaultEmbeddingPricingService(), store, Catalog());

        Assert.Equal(10m, (await service.GetPricingAsync("acme", "dep", ct))!.PricePer1M);
    }
}
