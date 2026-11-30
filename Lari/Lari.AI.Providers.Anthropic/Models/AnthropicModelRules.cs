using System.Text.RegularExpressions;

namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>
/// Facts the Models API does not report as capabilities, keyed by model id. Checked against the Anthropic
/// error documentation (forced tool use, extended thinking) on 2026-11-23. A value reported by the API wins;
/// this table only fills nulls, and an id it does not know stays fully unknown.
/// </summary>
public static partial class AnthropicModelRules
{
    private static readonly string[] ForcedToolChoiceRejectedPrefixes =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5-5", "claude-sonnet-5-5"];

    /// <summary>Rule-table capabilities for a model id (all null when the id is not covered).</summary>
    public static AnthropicModelCapabilities For(string modelId)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        var forcedToolsRejected = ForcedToolChoiceRejectedPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal));
        var manualThinkingRejected = IsClaude5(id)
            || id.StartsWith("claude-opus-4-7", StringComparison.Ordinal)
            || id.StartsWith("claude-opus-4-8", StringComparison.Ordinal);
        return new AnthropicModelCapabilities
        {
            ForcedToolChoice = forcedToolsRejected ? false : null,
            ThinkingEnabled = manualThinkingRejected ? false : null
        };
    }

    /// <summary>True for <c>claude-{family}-5</c> and <c>claude-{family}-5-*</c> ids (thinking is on by default).</summary>
    public static bool IsClaude5(string modelId) => Claude5().IsMatch(modelId ?? string.Empty);

    [GeneratedRegex("^claude-[a-z]+-5(?:-|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Claude5();
}
