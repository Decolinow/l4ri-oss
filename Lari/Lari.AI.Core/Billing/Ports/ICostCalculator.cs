using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Computes the cost of token usage.</summary>
public interface ICostCalculator
{
    /// <summary>
    /// Cost of <paramref name="usage"/> at <paramref name="pricing"/>, in the currency of the pricing.
    /// </summary>
    decimal Calculate(TokenUsage usage, ModelPricing pricing);
}
