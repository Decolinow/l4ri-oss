using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// A provider's live price table comes from the network (a community catalog, a provider list). A row with a negative rate would book a
/// negative cost, which lowers the spend of a budget; such a row is dropped, as if the provider had not listed the model.
/// </summary>
public class PricingServiceLiveTableSanityTests
{
    private sealed class TableProvider(string name, params ModelPricing[] table) : IPricingProvider
    {
        public string ProviderName { get; } = name;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(table.FirstOrDefault(item => item.ModelName == modelId));

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<ModelPricing>>(table);
    }

    [Theory]
    [InlineData(-1, 2, null, null)]
    [InlineData(1, -2, null, null)]
    [InlineData(1, 2, -0.5, null)]
    [InlineData(1, 2, null, -0.5)]
    public async Task AModelWithANegativeRateIsNotPricedFromTheLiveTable(double input, double output, double? cacheRead, double? cacheWrite)
    {
        var bad = new ModelPricing("bad", (decimal)input, (decimal)output, (decimal?)cacheRead, (decimal?)cacheWrite);
        var good = new ModelPricing("good", 1m, 2m);
        var service = new PricingService([new TableProvider("bedrock", bad, good)]);

        Assert.Null(await service.GetPricingAsync("bedrock", "bad", TestContext.Current.CancellationToken));
        Assert.NotNull(await service.GetPricingAsync("bedrock", "good", TestContext.Current.CancellationToken));
        var table = await service.GetProviderTableAsync("bedrock", TestContext.Current.CancellationToken);
        Assert.DoesNotContain(table!, item => item.ModelName == "bad");
    }

    [Fact]
    public async Task AModelWhoseTierHasANegativeRateIsNotPricedFromTheLiveTable()
    {
        var bad = new ModelPricing("tiered", 1m, 2m, Tiers: [new ModelPricingTier(200_000, 1m, -4m)]);
        var service = new PricingService([new TableProvider("vertex", bad)]);

        Assert.Null(await service.GetPricingAsync("vertex", "tiered", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AZeroRateIsKept()
    {
        var free = new ModelPricing("free", 0m, 0m, 0m, 0m);
        var service = new PricingService([new TableProvider("openrouter", free)]);

        Assert.NotNull(await service.GetPricingAsync("openrouter", "free", TestContext.Current.CancellationToken));
    }
}
