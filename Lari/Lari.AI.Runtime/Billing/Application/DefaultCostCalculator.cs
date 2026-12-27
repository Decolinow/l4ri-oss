using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// The default <see cref="ICostCalculator"/>: prices token usage with the model's price and logs a warning, once per model, when there is none.
/// </summary>
public sealed class DefaultCostCalculator(ILogger<DefaultCostCalculator>? logger = null) : ICostCalculator
{
    private static readonly ConcurrentDictionary<string, byte> WarnedModels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> WarnedCacheWriteModels = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public decimal Calculate(TokenUsage usage, ModelPricing pricing)
    {
        var promptTokens = (long)usage.InputTokens
            + (usage.CacheReadTokens ?? 0)
            + (usage.CacheWriteTokens ?? 0);
        var tier = pricing.Tiers?
            .Where(candidate => candidate.MinimumPromptTokens <= promptTokens)
            .OrderByDescending(candidate => candidate.MinimumPromptTokens)
            .FirstOrDefault();

        var inputRate = tier?.PricePer1MInput ?? pricing.PricePer1MInput;
        var outputRate = tier?.PricePer1MOutput ?? pricing.PricePer1MOutput;
        // Cached tokens remain billable input unless a provider publishes a
        // distinct cache rate. An explicit zero still represents free cache.
        var cacheReadRate = tier?.PricePer1MCacheRead
            ?? pricing.PricePer1MCacheRead
            ?? inputRate;
        var cacheWriteRate = tier?.PricePer1MCacheWrite
            ?? pricing.PricePer1MCacheWrite
            ?? inputRate;

        decimal cost = 0;
        cost += (usage.InputTokens / 1_000_000m) * inputRate;
        cost += (usage.OutputTokens / 1_000_000m) * outputRate;

        if (usage.CacheReadTokens.HasValue)
        {
            cost += (usage.CacheReadTokens.Value / 1_000_000m) * cacheReadRate;
        }

        if (usage.CacheWriteTokens is > 0
            && (tier?.PricePer1MCacheWrite ?? pricing.PricePer1MCacheWrite) is null
            && WarnedCacheWriteModels.TryAdd(pricing.ModelName, 0))
        {
            logger?.LogWarning(
                "Model {Model} has no cache-write price; {Tokens} cache-write tokens are priced at the input rate, so the cost can be an under-estimate. Add PricePer1MCacheWrite to its price.",
                pricing.ModelName, usage.CacheWriteTokens.Value);
        }

        if (usage.CacheWriteTokens.HasValue)
        {
            // Writes with the one-hour TTL have their own price; without it they fall back to the cache-write rate,
            // an under-estimate that is flagged once per model rather than failing the call.
            var oneHour = Math.Min(usage.CacheWrite1hTokens ?? 0, usage.CacheWriteTokens.Value);
            var oneHourRate = tier is not null ? tier.PricePer1MCacheWrite1h : pricing.PricePer1MCacheWrite1h;
            if (oneHour > 0 && oneHourRate is null)
            {
                if (WarnedModels.TryAdd(pricing.ModelName, 0))
                {
                    logger?.LogWarning(
                        "Model {Model} has no one-hour cache-write price; {Tokens} one-hour cache-write tokens are priced at the five-minute rate, so the cost is an under-estimate.",
                        pricing.ModelName, oneHour);
                }

                oneHour = 0;
            }

            cost += ((usage.CacheWriteTokens.Value - oneHour) / 1_000_000m) * cacheWriteRate;
            if (oneHour > 0)
            {
                cost += (oneHour / 1_000_000m) * oneHourRate!.Value;
            }
        }

        return cost;
    }
}
