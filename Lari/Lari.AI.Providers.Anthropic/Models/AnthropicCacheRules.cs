namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>
/// Minimum cacheable prompt length per model (https://platform.claude.com/docs/en/build-with-claude/prompt-caching),
/// checked on 2026-11-23. Below the minimum the API does not error: both cache fields are simply 0. The longest
/// matching id prefix wins; an unknown model has no known minimum.
/// </summary>
public static class AnthropicCacheRules
{
    private static readonly (string Prefix, int Tokens)[] Minimums =
    [
        ("claude-fable-5", 512),
        ("claude-mythos-5", 512),
        ("claude-opus-5", 512),
        ("claude-sonnet-5-5", 512),
        ("claude-sonnet-5-6", 512),
        ("claude-haiku-5-5", 512),
        ("claude-sonnet-5", 1024),
        ("claude-sonnet-4", 1024),
        ("claude-opus-4", 1024),
        ("claude-opus-4-7", 2048),
        ("claude-opus-4-6", 4096),
        ("claude-opus-4-5", 4096),
        ("claude-haiku-4-5", 4096)
    ];

    /// <summary>The minimum cacheable prompt length in tokens, or null when the model is not in the table.</summary>
    public static int? MinimumCacheableTokens(string modelId)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        (string Prefix, int Tokens)? best = null;
        foreach (var rule in Minimums)
            if (id.StartsWith(rule.Prefix, StringComparison.Ordinal) && (best is null || rule.Prefix.Length > best.Value.Prefix.Length))
                best = rule;
        return best?.Tokens;
    }
}
