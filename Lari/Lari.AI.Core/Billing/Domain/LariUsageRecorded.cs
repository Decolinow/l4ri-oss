namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Event published when a model call has been recorded.
/// </summary>
/// <param name="Tokens">Token usage of the call.</param>
/// <param name="EstimatedCost">Estimated cost; <c>null</c> when no price was known.</param>
/// <param name="Currency">Currency of the cost. Defaults to USD.</param>
public sealed record LariUsageRecorded(
    TokenUsage Tokens,
    decimal? EstimatedCost = null,
    string? Currency = "USD");
