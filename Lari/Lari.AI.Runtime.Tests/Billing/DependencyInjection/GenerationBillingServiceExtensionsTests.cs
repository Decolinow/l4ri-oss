using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.DependencyInjection;

public sealed class GenerationBillingServiceExtensionsTests
{
    [Fact]
    public void AddGenerationCostTracking_RegistersDefaultCalculatorAndUsageStore()
    {
        var services = new ServiceCollection();

        services.AddGenerationCostTracking();
        var provider = services.BuildServiceProvider();

        Assert.IsType<DefaultGenerationCostCalculator>(provider.GetRequiredService<IGenerationCostCalculator>());
        Assert.IsType<InMemoryGenerationUsageStore>(provider.GetRequiredService<IGenerationUsageStore>());
    }

    [Fact]
    public void AddGenerationCostTracking_DoesNotOverrideAnAlreadyRegisteredImplementation()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IGenerationCostCalculator, StubGenerationCostCalculator>();
        services.AddSingleton<IGenerationUsageStore, StubGenerationUsageStore>();

        services.AddGenerationCostTracking();
        var provider = services.BuildServiceProvider();

        Assert.IsType<StubGenerationCostCalculator>(provider.GetRequiredService<IGenerationCostCalculator>());
        Assert.IsType<StubGenerationUsageStore>(provider.GetRequiredService<IGenerationUsageStore>());
    }

    private sealed class StubGenerationCostCalculator : IGenerationCostCalculator
    {
        public GenerationUsageLineItem Calculate(string providerName, int units, GenerationPricing pricing)
            => new(pricing.Operation, providerName, units, pricing.UnitCost, units * pricing.UnitCost, pricing.Currency);
    }

    private sealed class StubGenerationUsageStore : IGenerationUsageStore
    {
        public ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(
            string tenantId,
            string? userId = null,
            string? providerName = null,
            DateTimeOffset? since = null,
            DateTimeOffset? until = null,
            int limit = 5_000,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<GenerationUsageRecord>>([]);

        public ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(
            string tenantId,
            DateTimeOffset? since = null,
            DateTimeOffset? until = null,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<GenerationUsageTotal>>([]);
    }
}
