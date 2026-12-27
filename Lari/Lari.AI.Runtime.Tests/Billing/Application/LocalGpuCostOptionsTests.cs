using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class LocalGpuCostOptionsTests
{
    [Fact]
    public void TheHourlyCostIsEnergyPlusDepreciation()
    {
        Assert.Equal(0.201m, new LocalGpuCostOptions().HourlyCost);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Billing:LocalGpu:PowerWatts"] = "500",
            ["Lari:Billing:LocalGpu:EnergyPricePerKwh"] = "0.2",
            ["Lari:Billing:LocalGpu:CardPrice"] = "1000",
            ["Lari:Billing:LocalGpu:LifetimeHours"] = "5000"
        }).Build();

        Assert.Equal(0.3m, LocalGpuCostOptions.FromConfiguration(configuration).HourlyCost);
    }

    [Theory]
    [InlineData("PowerWatts", "-1")]
    [InlineData("CardPrice", "cheap")]
    [InlineData("LifetimeHours", "0")]
    public void AValueThatCannotBeReadIsRefused(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"Lari:Billing:LocalGpu:{key}"] = value })
            .Build();

        Assert.Throws<InvalidOperationException>(() => LocalGpuCostOptions.FromConfiguration(configuration));
    }
}
