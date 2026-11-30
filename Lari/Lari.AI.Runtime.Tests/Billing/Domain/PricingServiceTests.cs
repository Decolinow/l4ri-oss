using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

public class PricingServiceTests
{
    [Fact]
    public async Task GetPricingAsync_WhenProviderUnknown_ReturnsNull()
    {
        var service = new PricingService([new FakePricingProvider("openrouter")]);

        var pricing = await service.GetPricingAsync("unknown-provider", "gpt", TestContext.Current.CancellationToken);

        Assert.Null(pricing);
    }

    [Fact]
    public async Task GetPricingAsync_WhenModelNotListed_ReturnsNull()
    {
        var provider = new FakePricingProvider("openrouter", new ModelPricing("gpt-4", 1, 2));
        var service = new PricingService([provider]);

        var pricing = await service.GetPricingAsync("openrouter", "not-listed", TestContext.Current.CancellationToken);

        Assert.Null(pricing);
    }

    [Fact]
    public async Task GetPricingAsync_CalledTwiceWithinCacheWindow_OnlyCallsProviderOnce()
    {
        var provider = new FakePricingProvider("openrouter", new ModelPricing("gpt-4", 1, 2));
        var service = new PricingService([provider], cacheDuration: TimeSpan.FromMinutes(10));

        var first = await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);
        var second = await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        Assert.Equal(1, provider.CallCount);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task GetPricingAsync_WhenCacheExpiredAndProviderFails_FallsBackToStaleData()
    {
        var provider = new FakePricingProvider("openrouter", new ModelPricing("gpt-4", 1, 2));
        // Near-zero TTL: the second call below always finds the cache expired,
        // forcing the refresh path (and its failure fallback) to run.
        var service = new PricingService([provider], cacheDuration: TimeSpan.FromTicks(1));
        await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        provider.ForceNextCallToThrow();
        var pricing = await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.CallCount);
        Assert.NotNull(pricing);
        Assert.Equal("gpt-4", pricing!.ModelName);
    }

    [Fact]
    public async Task GetPricingAsync_WhenCacheExpiredAndProviderSucceeds_RefreshesCachedValue()
    {
        var provider = new FakePricingProvider("openrouter", new ModelPricing("gpt-4", 1, 2));
        var service = new PricingService([provider], cacheDuration: TimeSpan.FromTicks(1));
        await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        provider.UpdatePricing(new ModelPricing("gpt-4", 5, 6));
        var pricing = await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.CallCount);
        Assert.Equal(5, pricing!.PricePer1MInput);
    }

    [Fact]
    public async Task GetPricingAsync_WhenProviderFailsWithNoCache_ReturnsNull()
    {
        var provider = new FakePricingProvider("openrouter");
        provider.ForceNextCallToThrow();
        var service = new PricingService([provider]);

        var pricing = await service.GetPricingAsync("openrouter", "gpt-4", TestContext.Current.CancellationToken);

        Assert.Null(pricing);
    }

    private sealed class FakePricingProvider(string providerName, params ModelPricing[] pricing) : IPricingProvider
    {
        private IEnumerable<ModelPricing> _pricing = pricing;
        private bool _throwOnNextCall;

        public string ProviderName { get; } = providerName;

        public int CallCount { get; private set; }

        public void ForceNextCallToThrow() => _throwOnNextCall = true;

        public void UpdatePricing(params ModelPricing[] newPricing) => _pricing = newPricing;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(_pricing.FirstOrDefault(p => p.ModelName == modelId));

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (_throwOnNextCall)
            {
                _throwOnNextCall = false;
                throw new InvalidOperationException("Simulated provider outage.");
            }

            return Task.FromResult(_pricing);
        }
    }
}
