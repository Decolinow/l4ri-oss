using System.Text.RegularExpressions;
using Lari.AI.Providers.Anthropic.Configuration;

namespace Lari.AI.Providers.Anthropic.Models;

/// <summary>
/// Facts the Models API does not report as capabilities, keyed by model id. Checked against the Anthropic
/// error documentation (forced tool use, extended thinking) on 2026-11-23. A value reported by the API wins;
/// this table only fills nulls, and an id it does not know stays fully unknown.
/// </summary>
public static partial class AnthropicModelRules
{
    private static readonly string[] ForcedToolChoiceRejectedPrefixes =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5-5", "claude-opus-5-6", "claude-sonnet-5-5", "claude-sonnet-5-6"];

    // Models that refuse thinking: {type: disabled} (the Models API list can omit the capability).
    private static readonly string[] ThinkingDisableRejectedPrefixes = ["claude-fable-5-2", "claude-opus-5-5", "claude-opus-5-6", "claude-sonnet-5-6"];

    // Claude Sonnet 5.6 and Opus 5.6 take adaptive thinking only and the five effort levels (their "what's new" pages and the
    // Opus 5.6 migration guide, checked 2026-12-22).
    private static readonly string[] AdaptiveOnlyPrefixes = ["claude-opus-5-6", "claude-sonnet-5-6"];
    private static readonly IReadOnlySet<string> AllEffortLevels = new HashSet<string>(["low", "medium", "high", "xhigh", "max"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> NoEffortLevels = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Rule-table capabilities for a model id (all null when the id is not covered).</summary>
    public static AnthropicModelCapabilities For(string modelId)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        var forcedToolsRejected = ForcedToolChoiceRejectedPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal));
        var manualThinkingRejected = IsClaude5(id)
            || id.StartsWith("claude-opus-4-7", StringComparison.Ordinal)
            || id.StartsWith("claude-opus-4-8", StringComparison.Ordinal);
        var adaptiveOnly = AdaptiveOnlyPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal));
        return new AnthropicModelCapabilities
        {
            ThinkingBetweenTools = adaptiveOnly ? false : null,
            EffortLevels = adaptiveOnly ? AllEffortLevels : NoEffortLevels,
            ForcedToolChoice = forcedToolsRejected ? false : null,
            ThinkingEnabled = manualThinkingRejected ? false : null,
            ThinkingDisabled = ThinkingDisableRejectedPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal)) ? false : null
        };
    }

    // Models the server-side fallback page lists (checked 2026-12-23).
    private static readonly string[] ServerSideFallbackPrefixes =
        ["claude-fable-5", "claude-mythos-5-", "claude-opus-5", "claude-sonnet-5-5", "claude-sonnet-5-6"];

    /// <summary>True when the model accepts the <c>fallbacks</c> request field.</summary>
    public static bool SupportsServerSideFallback(string modelId)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        return ServerSideFallbackPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal));
    }

    // Executor model prefix -> the advisor prefixes it accepts (advisor tool "Model compatibility", checked 2026-12-24).
    // Longer prefixes come first. An executor not listed here gets no advisor.
    private static readonly string[] Newest = ["claude-mythos-5-2", "claude-fable-5-2"];
    private static readonly string[] Frontier =
        [.. Newest, "claude-mythos-5-1", "claude-fable-5-1", "claude-mythos-5", "claude-fable-5", "claude-opus-5-6", "claude-opus-5-5", "claude-opus-5"];
    private static readonly string[] Sonnet55 = [.. Frontier, "claude-sonnet-5-6", "claude-sonnet-5-5"];
    private static readonly string[] Opus4 = [.. Sonnet55, "claude-opus-4-8", "claude-opus-4-7"];
    private static readonly string[] Sonnet5 = [.. Opus4, "claude-sonnet-5", "claude-haiku-5-5"];
    private static readonly string[] Opus46 = [.. Sonnet5, "claude-opus-4-6"];
    private static readonly string[] Sonnet46 = [.. Opus46, "claude-sonnet-4-6"];
    private static readonly (string Executor, string[] Advisors)[] AdvisorPairs =
    [
        ("claude-fable-5-2", Newest), ("claude-mythos-5-2", Newest),
        ("claude-fable-5-1", [.. Newest, "claude-mythos-5-1", "claude-fable-5-1"]),
        ("claude-mythos-5-1", [.. Newest, "claude-mythos-5-1", "claude-fable-5-1"]),
        ("claude-fable-5", Frontier), ("claude-mythos-5", Frontier),
        ("claude-opus-5", Frontier),
        ("claude-sonnet-5-6", [.. Frontier, "claude-sonnet-5-6"]),
        ("claude-sonnet-5-5", Sonnet55),
        ("claude-opus-4-8", Opus4), ("claude-opus-4-7", Opus4),
        ("claude-sonnet-5", Sonnet5), ("claude-haiku-5-5", Sonnet5),
        ("claude-opus-4-6", Opus46),
        ("claude-sonnet-4-6", Sonnet46), ("claude-haiku-4-5", Sonnet46)
    ];

    /// <summary>
    /// Whether <paramref name="advisorModel"/> may advise <paramref name="executorModel"/> with the advisor tool; with a null
    /// executor, whether any model accepts it as an advisor.
    /// </summary>
    public static bool CanAdvise(string advisorModel, string? executorModel)
    {
        var advisor = advisorModel?.Trim().ToLowerInvariant() ?? string.Empty;
        if (executorModel is null) return Sonnet46.Any(model => IsModel(advisor, model));
        var executor = executorModel.Trim().ToLowerInvariant();
        foreach (var (prefix, advisors) in AdvisorPairs)
        {
            if (IsModel(executor, prefix)) return advisors.Any(model => IsModel(advisor, model));
        }

        return false;
    }

    // The id itself or its dated form, never a later model that starts the same (claude-opus-5 is not claude-opus-5-5).
    private static bool IsModel(string id, string model)
        => id == model || (id.StartsWith(model + "-", StringComparison.Ordinal) && id.Length == model.Length + 9
            && id[(model.Length + 1)..].All(char.IsAsciiDigit));

    private static readonly string[] SamplingRejectedPrefixes = ["claude-opus-4-7", "claude-opus-4-8"];

    /// <summary>
    /// Why <c>temperature</c>, <c>top_p</c> and <c>top_k</c> cannot be sent for a model and API version, as the end of a sentence
    /// ("... because <i>reason</i>"); null when they can.
    /// </summary>
    public static string? SamplingRefusal(string modelId, string apiVersion)
    {
        var id = modelId?.Trim().ToLowerInvariant() ?? string.Empty;
        if (IsClaude5(id) || SamplingRejectedPrefixes.Any(prefix => id.StartsWith(prefix, StringComparison.Ordinal)))
            return $"model {modelId} does not accept sampling parameters";
        // ISO dates order as text.
        return string.CompareOrdinal(apiVersion, AnthropicOptions.DefaultApiVersion) >= 0
            ? $"Anthropic API version {apiVersion} does not accept sampling parameters"
            : null;
    }

    /// <summary>Whether the model accepts <c>output_config.task_budget</c> (beta <c>task-budgets-2026-03-13</c>).</summary>
    public static bool SupportsTaskBudget(string modelId) => TaskBudgetModels().IsMatch(modelId ?? string.Empty);

    [GeneratedRegex("^claude-(?:opus-4-[78]|opus-5|sonnet-5-[56]|haiku-5-5|fable-5|mythos-5|mythos-preview)(?:-|@|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaskBudgetModels();

    /// <summary>True for <c>claude-{family}-5</c> and <c>claude-{family}-5-*</c> ids (thinking is on by default).</summary>
    public static bool IsClaude5(string modelId) => Claude5().IsMatch(modelId ?? string.Empty);

    [GeneratedRegex("^claude-[a-z]+-5(?:-|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Claude5();
}
