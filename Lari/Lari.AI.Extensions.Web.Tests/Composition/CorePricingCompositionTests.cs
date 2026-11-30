using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Composition;

public sealed class CorePricingCompositionTests
{
    [Fact]
    public void AddLariWebAndCoreBillingShareSingleRuntimePricingDefaults()
    {
        var services = new ServiceCollection();

        services.AddLariWeb();
        services.AddLariCoreBillingServices(new ConfigurationBuilder().Build());

        var pricing = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IPricingService));
        var cost = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICostCalculator));
        Assert.Equal(typeof(PricingService), pricing.ImplementationType);
        Assert.Equal(typeof(DefaultCostCalculator), cost.ImplementationType);
    }
}
