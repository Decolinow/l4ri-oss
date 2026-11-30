using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>The default <see cref="IGenerationCostCalculator"/>.</summary>
public sealed class DefaultGenerationCostCalculator : IGenerationCostCalculator
{
    /// <inheritdoc />
    public GenerationUsageLineItem Calculate(string providerName, int units, GenerationPricing pricing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentNullException.ThrowIfNull(pricing);
        if (units < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(units), units, "Units must not be negative.");
        }

        var totalCost = units * pricing.UnitCost;

        return new GenerationUsageLineItem(
            pricing.Operation,
            providerName,
            units,
            pricing.UnitCost,
            totalCost,
            pricing.Currency);
    }
}
