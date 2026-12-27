using Lari.AI.Core.Billing.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Reads the tokens a provider reported (<see cref="UsageDetails"/>) into a <see cref="TokenUsage"/>, so the main model loop, the supporting
/// calls and the vision tool all count the same tokens: cache writes (which carry the image of an Anthropic call), cache reads, reasoning and the
/// one-hour part of the cache writes, not only input and output.
/// </summary>
internal static class ProviderUsage
{
    /// <summary>The additional-count key under which providers report tokens written to the prompt cache.</summary>
    internal const string CacheWriteKey = "cache_write_input_tokens";

    /// <summary>The additional-count key for the part of the cache writes made with the one-hour lifetime.</summary>
    internal const string CacheWrite1hKey = "cache_write_1h_input_tokens";

    /// <summary>The additional-count key for what the provider says the call cost, in billionths of a US dollar.</summary>
    internal const string ReportedCostKey = "reported_cost_usd_nanos";

    /// <summary>
    /// The additional-count key for what a call costs outside its tokens (a code execution container), in billionths of a US dollar.
    /// </summary>
    internal const string ServerToolCostKey = "server_tool_cost_usd_nanos";

    /// <summary>The consultations of an advisor model the call made.</summary>
    internal static int AdvisorCalls(UsageDetails usage) => (int)Count(usage, "advisor_calls");

    /// <summary>The tokens of the advisor model, billed at its own price; <c>null</c> when none was consulted.</summary>
    internal static TokenUsage? AdvisorTokens(UsageDetails usage)
        => AdvisorCalls(usage) == 0
            ? null
            : new TokenUsage(
                ToInt(Count(usage, "advisor_input_tokens")) ?? 0,
                ToInt(Count(usage, "advisor_output_tokens")) ?? 0,
                ToInt(Count(usage, "advisor_cache_read_input_tokens")),
                ToInt(Count(usage, "advisor_cache_write_input_tokens")));

    private static long Count(UsageDetails usage, string key) => usage.AdditionalCounts?.GetValueOrDefault(key) ?? 0;

    /// <summary>What the call cost outside its tokens in US dollars; zero when nothing did.</summary>
    internal static decimal ServerToolCost(UsageDetails usage)
        => usage.AdditionalCounts is { } counts && counts.TryGetValue(ServerToolCostKey, out var nanos) && nanos > 0
            ? nanos / 1_000_000_000m
            : 0m;

    /// <summary>What the provider says the call cost in US dollars, or <c>null</c> when it did not say.</summary>
    internal static decimal? ReportedCost(UsageDetails usage)
        => usage.AdditionalCounts is { } counts && counts.TryGetValue(ReportedCostKey, out var nanos) && nanos >= 0
            ? nanos / 1_000_000_000m
            : null;

    /// <summary>The tokens of the provider's report; counts it did not report stay <c>null</c>.</summary>
    internal static TokenUsage ToTokenUsage(UsageDetails usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return new TokenUsage(
            ToInt(usage.InputTokenCount) ?? 0,
            ToInt(usage.OutputTokenCount) ?? 0,
            ToInt(usage.CachedInputTokenCount),
            CacheWriteTokens(usage),
            ToInt(usage.ReasoningTokenCount),
            CacheWrite1hTokens(usage));
    }

    /// <summary>The tokens written to the prompt cache, or <c>null</c> when the provider reported none.</summary>
    internal static int? CacheWriteTokens(UsageDetails usage)
        => usage.AdditionalCounts is { } counts && counts.TryGetValue(CacheWriteKey, out var write) ? ToInt(write) : null;

    /// <summary>The part of the cache writes made with the one-hour lifetime, or <c>null</c> when the provider reported none.</summary>
    internal static int? CacheWrite1hTokens(UsageDetails usage)
        => usage.AdditionalCounts is { } counts && counts.TryGetValue(CacheWrite1hKey, out var write) ? ToInt(write) : null;

    private static int? ToInt(long? value) => value is { } count ? (int)Math.Clamp(count, 0L, int.MaxValue) : null;
}
