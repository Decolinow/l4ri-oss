namespace Lari.AI.Providers.Amazon.Configuration;

/// <summary>
/// Reads the model-specific module parameters (caching, reasoning, service tier, ...) from one lookup, so the host-configuration
/// path (<c>Modules:amazon:*</c>) and the per-tenant path (module parameters of a tenant) parse them identically.
/// A missing or empty value keeps the default; whether a value is acceptable is decided by <see cref="BedrockOptionsValidator"/>.
/// </summary>
public static class BedrockOptionsReader
{
    /// <summary>Names of the model-specific parameters that <see cref="Apply"/> reads.</summary>
    public static readonly string[] ParameterNames =
    [
        "ApiKey", "PromptCaching", "CacheTtl", "CacheTools", "CacheConversation", "ReasoningStyle", "DefaultEffort",
        "InterleavedThinking", "AnthropicBeta", "ForcedToolChoicePolicy", "ServiceTier", "Latency", "GuardrailTrace",
        "GuardrailStreamProcessingMode", "RetryMode", "IncludeInferenceProfiles"
    ];

    /// <summary>Copies the model-specific parameters found by <paramref name="get"/> onto <paramref name="options"/>. Missing or blank values are skipped; booleans that do not parse are ignored; choice values are canonicalized to the documented casing when they match case-insensitively.</summary>
    /// <param name="options">Options to update.</param>
    /// <param name="get">Lookup from parameter name to value, or <see langword="null"/> when absent.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public static void Apply(BedrockOptions options, Func<string, string?> get)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(get);

        string? Text(string name) => get(name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
        bool? Flag(string name) => Text(name) is { } value && bool.TryParse(value, out var parsed) ? parsed : null;

        if (Text("ApiKey") is { } apiKey) options.ApiKey = apiKey;
        if (Flag("PromptCaching") is { } caching) options.PromptCaching = caching;
        if (Text("CacheTtl") is { } ttl) options.CacheTtl = ttl.ToLowerInvariant();
        if (Flag("CacheTools") is { } cacheTools) options.CacheTools = cacheTools;
        if (Flag("CacheConversation") is { } cacheConversation) options.CacheConversation = cacheConversation;
        if (Text("ReasoningStyle") is { } style) options.ReasoningStyle = Canonical(style, BedrockOptionsValidator.ReasoningStyles);
        if (Text("DefaultEffort") is { } effort) options.DefaultEffort = effort.ToLowerInvariant();
        if (Flag("InterleavedThinking") is { } interleaved) options.InterleavedThinking = interleaved;
        if (Text("AnthropicBeta") is { } beta) options.AnthropicBeta = beta;
        if (Text("ForcedToolChoicePolicy") is { } policy) options.ForcedToolChoicePolicy = Canonical(policy, BedrockOptionsValidator.ForcedToolChoicePolicies);
        if (Text("ServiceTier") is { } tier) options.ServiceTier = tier.ToLowerInvariant();
        if (Text("Latency") is { } latency) options.Latency = latency.ToLowerInvariant();
        if (Text("GuardrailTrace") is { } trace) options.GuardrailTrace = trace.ToLowerInvariant();
        if (Text("GuardrailStreamProcessingMode") is { } mode) options.GuardrailStreamProcessingMode = mode.ToLowerInvariant();
        if (Text("RetryMode") is { } retry) options.RetryMode = Canonical(retry, BedrockOptionsValidator.RetryModes);
        if (Flag("IncludeInferenceProfiles") is { } profiles) options.IncludeInferenceProfiles = profiles;
    }

    private static string Canonical(string value, IReadOnlyList<string> allowed)
        => allowed.FirstOrDefault(item => item.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;

    /// <summary>The beta values of <see cref="BedrockOptions.AnthropicBeta"/>, trimmed and without duplicates.</summary>
    public static IReadOnlyList<string> SplitBeta(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).ToArray();
}
