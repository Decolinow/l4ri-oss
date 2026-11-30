using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Computes a <see cref="GenerationUsageLineItem"/> for one generation call.</summary>
public interface IGenerationCostCalculator
{
    /// <summary>Prices <paramref name="units"/> billed by the provider at <paramref name="pricing"/>.</summary>
    GenerationUsageLineItem Calculate(string providerName, int units, GenerationPricing pricing);
}
