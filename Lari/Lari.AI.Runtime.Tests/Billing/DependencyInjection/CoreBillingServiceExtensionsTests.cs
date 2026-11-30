using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.DependencyInjection;

public sealed class CoreBillingServiceExtensionsTests
{
    [Fact]
    public async Task RegistersBillingDefaultsAndSeedsConfiguredEmbeddingPrices()
    {
        var configuration = CreateConfiguration(new Dictionary<string, string?>
        {
            ["EmbeddingPricing:Overrides:0:Provider"] = "openrouter",
            ["EmbeddingPricing:Overrides:0:ModelName"] = "text-embedding-3-small",
            ["EmbeddingPricing:Overrides:0:PricePer1M"] = "0.02",
            ["EmbeddingPricing:Overrides:0:Currency"] = "USD"
        });
        var services = new ServiceCollection();

        services.AddLariCoreBillingServices(configuration);
        services.AddLariCoreBillingServices(configuration);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IPricingService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingPricingOverrideStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingPricingService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICostCalculator));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IBudgetService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IBudgetProgressService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingUsageTracker));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IUsageAnalyticsService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IGenerationCostCalculator));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IGenerationUsageStore));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(ModuleDescriptor)
            && descriptor.ImplementationInstance is ModuleDescriptor module
            && module.Name == "usage-analytics");

        using var provider = services.BuildServiceProvider();
        Assert.IsType<PricingService>(provider.GetRequiredService<IPricingService>());
        Assert.IsType<DefaultCostCalculator>(provider.GetRequiredService<ICostCalculator>());
        Assert.IsType<PersistedEmbeddingPricingService>(provider.GetRequiredService<IEmbeddingPricingService>());
        var overrides = await provider.GetRequiredService<IEmbeddingPricingOverrideStore>()
            .ListAsync(TestContext.Current.CancellationToken);
        var configured = Assert.Single(overrides);
        Assert.Equal("openrouter", configured.Provider);
        Assert.Equal("text-embedding-3-small", configured.ModelName);
        Assert.Equal(0.02m, configured.PricePer1M);
    }

    [Fact]
    public void PreservesHostBillingOverridesAndExistingModuleDescriptor()
    {
        var customPricing = Mock.Of<IEmbeddingPricingService>();
        var customOverrides = Mock.Of<IEmbeddingPricingOverrideStore>();
        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingPricingService>(customPricing);
        services.AddSingleton<IEmbeddingPricingOverrideStore>(customOverrides);
        services.AddSingleton(new ModuleDescriptor("usage-analytics", ModuleCategory.Analytics, "Custom"));

        services.AddLariCoreBillingServices(CreateConfiguration());
        services.AddLariCoreBillingServices(CreateConfiguration());

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingPricingService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEmbeddingPricingOverrideStore));
        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(ModuleDescriptor)
            && descriptor.ImplementationInstance is ModuleDescriptor module
            && module.Name == "usage-analytics");
        using var provider = services.BuildServiceProvider();
        Assert.Same(customPricing, provider.GetRequiredService<IEmbeddingPricingService>());
        Assert.Same(customOverrides, provider.GetRequiredService<IEmbeddingPricingOverrideStore>());
    }

    private static IConfiguration CreateConfiguration(Dictionary<string, string?>? values = null)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values ?? new Dictionary<string, string?>())
            .Build();
}
