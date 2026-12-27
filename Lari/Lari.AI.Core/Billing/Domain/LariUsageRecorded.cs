using System.Text.Json.Serialization;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// Event published when a model call has been recorded.
/// </summary>
/// <param name="Tokens">Token usage of the call.</param>
/// <param name="EstimatedCost">Estimated cost; <c>null</c> when no price was known.</param>
/// <param name="Currency">Currency of the cost. Defaults to USD.</param>
/// <param name="CacheReadWeight">
/// How much a cache-read token counts against a token budget, from 0 to 1: the cache-read price over the input price of the model that
/// served the call, or the configured default when its price list has no such figure. <c>null</c> when the call read nothing from the cache.
/// </param>
/// <param name="BudgetTokens">Tokens the call counts against a token budget: <see cref="TokenUsage.ProcessedTokens"/> at <paramref name="CacheReadWeight"/>.</param>
public sealed record LariUsageRecorded(
    TokenUsage Tokens,
    decimal? EstimatedCost = null,
    string? Currency = "USD",
    decimal? CacheReadWeight = null,
    int? BudgetTokens = null)
{
    /// <summary>Consultations of an advisor model made by the call (their cost is in <see cref="EstimatedCost"/>); <c>null</c> when none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AdvisorCalls { get; init; }
}
