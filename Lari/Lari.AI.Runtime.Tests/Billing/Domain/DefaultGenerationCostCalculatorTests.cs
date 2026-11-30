using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

public class DefaultGenerationCostCalculatorTests
{
    [Fact]
    public void Calculate_MultipliesUnitsByUnitCost()
    {
        var calculator = new DefaultGenerationCostCalculator();
        var pricing = new GenerationPricing("image-generate", UnitCost: 0.04m);

        var lineItem = calculator.Calculate("google", units: 3, pricing);

        Assert.Equal("image-generate", lineItem.Operation);
        Assert.Equal("google", lineItem.ProviderName);
        Assert.Equal(3, lineItem.Units);
        Assert.Equal(0.04m, lineItem.UnitCost);
        Assert.Equal(0.12m, lineItem.TotalCost);
        Assert.Equal("USD", lineItem.Currency);
    }

    [Fact]
    public void Calculate_WithZeroUnits_ReturnsZeroCost()
    {
        var calculator = new DefaultGenerationCostCalculator();
        var pricing = new GenerationPricing("video-generate-second", UnitCost: 0.5m);

        var lineItem = calculator.Calculate("amazon", units: 0, pricing);

        Assert.Equal(0m, lineItem.TotalCost);
    }

    [Fact]
    public void Calculate_UsesPricingCurrency()
    {
        var calculator = new DefaultGenerationCostCalculator();
        var pricing = new GenerationPricing("voice-synthesize", UnitCost: 0.001m, Currency: "BRL");

        var lineItem = calculator.Calculate("elevenlabs", units: 1000, pricing);

        Assert.Equal("BRL", lineItem.Currency);
        Assert.Equal(1m, lineItem.TotalCost);
    }

    [Fact]
    public void Calculate_WithNegativeUnits_Throws()
    {
        var calculator = new DefaultGenerationCostCalculator();
        var pricing = new GenerationPricing("image-generate", UnitCost: 0.04m);

        Assert.Throws<ArgumentOutOfRangeException>(() => calculator.Calculate("google", units: -1, pricing));
    }

    [Fact]
    public void Calculate_WithBlankProviderName_Throws()
    {
        var calculator = new DefaultGenerationCostCalculator();
        var pricing = new GenerationPricing("image-generate", UnitCost: 0.04m);

        Assert.Throws<ArgumentException>(() => calculator.Calculate("  ", units: 1, pricing));
    }
}
