using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

public class DefaultCostCalculatorTests
{
    private sealed class WarningCounter : Microsoft.Extensions.Logging.ILogger<DefaultCostCalculator>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings++;
        }
    }

    [Fact]
    public void Calculate_WarnsOncePerModelWhenCacheWritesHaveNoPrice()
    {
        var logger = new WarningCounter();
        var calculator = new DefaultCostCalculator(logger);
        var usage = new TokenUsage(InputTokens: 0, OutputTokens: 0, CacheWriteTokens: 1_000_000);

        var first = calculator.Calculate(usage, new ModelPricing("no-cache-write-price-model", 2m, 0m));
        calculator.Calculate(usage, new ModelPricing("no-cache-write-price-model", 2m, 0m));
        calculator.Calculate(usage, new ModelPricing("priced-cache-write-model", 2m, 0m, PricePer1MCacheWrite: 3m));

        Assert.Equal(2m, first);
        Assert.Equal(1, logger.Warnings);
    }

    [Fact]
    public void Calculate_WithOnlyInputAndOutputTokens_SumsBothAtPer1MRate()
    {
        var calculator = new DefaultCostCalculator();
        var usage = new TokenUsage(InputTokens: 2_000_000, OutputTokens: 1_000_000);
        var pricing = new ModelPricing("gpt-4", PricePer1MInput: 3m, PricePer1MOutput: 6m);

        var cost = calculator.Calculate(usage, pricing);

        Assert.Equal(12m, cost); // 2 * 3 + 1 * 6
    }

    [Fact]
    public void Calculate_WhenCacheTokensPresentAndPriced_IncludesCacheCost()
    {
        var calculator = new DefaultCostCalculator();
        var usage = new TokenUsage(InputTokens: 1_000_000, OutputTokens: 0, CacheReadTokens: 1_000_000, CacheWriteTokens: 1_000_000);
        var pricing = new ModelPricing(
            "gpt-4",
            PricePer1MInput: 1m,
            PricePer1MOutput: 0m,
            PricePer1MCacheRead: 0.1m,
            PricePer1MCacheWrite: 0.5m);

        var cost = calculator.Calculate(usage, pricing);

        Assert.Equal(1.6m, cost); // 1 (input) + 0.1 (cache read) + 0.5 (cache write)
    }

    [Fact]
    public void Calculate_WhenCacheTokensHaveNoSpecificPrice_UsesNormalInputRate()
    {
        var calculator = new DefaultCostCalculator();
        var usage = new TokenUsage(InputTokens: 1_000_000, OutputTokens: 0, CacheReadTokens: 1_000_000);
        var pricing = new ModelPricing("gpt-4", PricePer1MInput: 1m, PricePer1MOutput: 0m);

        var cost = calculator.Calculate(usage, pricing);

        Assert.Equal(2m, cost);
    }

    [Fact]
    public void Calculate_UsesTheMatchingLongContextTierForAllTokenCategories()
    {
        var calculator = new DefaultCostCalculator();
        var pricing = new ModelPricing(
            "haiku",
            PricePer1MInput: 0.1m,
            PricePer1MOutput: 0.5m,
            PricePer1MCacheRead: 0.01m,
            PricePer1MCacheWrite: 0.125m,
            Tiers:
            [
                new ModelPricingTier(
                    MinimumPromptTokens: 100_001,
                    PricePer1MInput: 0.5m,
                    PricePer1MOutput: 2.5m,
                    PricePer1MCacheRead: 0.05m,
                    PricePer1MCacheWrite: 0.625m)
            ]);

        var cost = calculator.Calculate(
            new TokenUsage(InputTokens: 50_000, OutputTokens: 1_000, CacheReadTokens: 50_001, CacheWriteTokens: 0),
            pricing);

        Assert.Equal(0.025m + 0.0025m + 0.00250005m, cost);
    }

    [Fact]
    public void Calculate_WithZeroTokens_ReturnsZero()
    {
        var calculator = new DefaultCostCalculator();
        var usage = new TokenUsage(0, 0);
        var pricing = new ModelPricing("gpt-4", 3m, 6m);

        var cost = calculator.Calculate(usage, pricing);

        Assert.Equal(0m, cost);
    }
}
