using System.Text.RegularExpressions;

namespace Lari.AI.Providers.Amazon.Models;

/// <summary>How a Claude model on Bedrock takes its reasoning request.</summary>
public enum BedrockThinkingStyle
{
    /// <summary>Not a recognised Claude model (another vendor, an opaque ARN): no reasoning field is sent unless the operator forces a style.</summary>
    None,

    /// <summary><c>thinking: {type: enabled, budget_tokens}</c> only; adaptive is not available.</summary>
    Budget,

    /// <summary>Adaptive and the deprecated budget form both work (Opus 4.6, Sonnet 4.6).</summary>
    BudgetOrAdaptive,

    /// <summary>Adaptive only; <c>enabled</c> answers 400 (Opus 4.7 and later, every Claude 5 model).</summary>
    Adaptive
}

/// <summary>How a model answers an explicit request to turn thinking off.</summary>
public enum BedrockThinkingOff
{
    /// <summary>Thinking is off unless asked for: omit the field.</summary>
    Omit,

    /// <summary><c>thinking: {type: disabled}</c> is accepted.</summary>
    Disabled,

    /// <summary>Only <c>thinking: {type: between_tools}</c> is accepted (Claude Sonnet 5.5).</summary>
    BetweenTools,

    /// <summary>Thinking cannot be turned off; the request is sent without a thinking field.</summary>
    Impossible
}

/// <summary>What the rule table knows about one model id.</summary>
public sealed record BedrockModelProfile
{
    /// <summary>The id is an Anthropic Claude model.</summary>
    public bool IsClaude { get; init; }
    /// <summary>The id is an Amazon Nova model.</summary>
    public bool IsNova { get; init; }
    /// <summary>Claude family name taken from the id: <c>opus</c>, <c>sonnet</c>, <c>haiku</c>, <c>fable</c> or <c>mythos</c>; empty otherwise.</summary>
    public string Family { get; init; } = string.Empty;
    /// <summary>Major version of the Claude model (for example 4 or 5); 0 when not a recognised Claude id.</summary>
    public int Major { get; init; }
    /// <summary>Minor version of the Claude model (0 when the id carries none).</summary>
    public int Minor { get; init; }
    /// <summary>How the model takes its reasoning request.</summary>
    public BedrockThinkingStyle ThinkingStyle { get; init; }
    /// <summary>How the model answers an explicit request to turn thinking off.</summary>
    public BedrockThinkingOff ThinkingOff { get; init; }

    /// <summary>Thinking runs when the request has no thinking field (Claude 5 and later).</summary>
    public bool ThinkingByDefault { get; init; }

    /// <summary>The model rejects a forced tool call even without an explicit thinking request (Fable, Mythos, Opus 5.5, Sonnet 5.5; the rule the Anthropic provider uses, from Anthropic's error documentation).</summary>
    public bool ForcedToolChoiceRejected { get; init; }

    /// <summary>Effort levels accepted in <c>outputConfig.effort</c>; empty when the model takes none.</summary>
    public IReadOnlySet<string> EffortLevels { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The model accepts <c>cachePoint</c> blocks. Unknown ids (ARNs, other vendors) answer false here.</summary>
    public bool SupportsCaching { get; init; }

    /// <summary>The model lists the one-hour cache TTL; otherwise only five-minute checkpoints are sent and no TTL field.</summary>
    public bool SupportsCacheTtl1h { get; init; }
    /// <summary>The model accepts a <c>cachePoint</c> after the tool definitions (Claude).</summary>
    public bool SupportsCachePointInTools { get; init; }

    /// <summary>Smallest prompt prefix a checkpoint can cache, or null when unknown.</summary>
    public int? MinimumCacheableTokens { get; init; }

    /// <summary>Accepts one of <c>temperature</c> and <c>top_p</c>, not both (Claude 4.5 and later).</summary>
    public bool SingleSamplingParameter { get; init; }

    /// <summary>
    /// The model no longer accepts <c>temperature</c>, <c>top_p</c> or <c>top_k</c> at all (Claude Opus 4.7 and later, every
    /// Claude 5 model; AWS model card "Sampling parameters no longer supported"). They are dropped whether or not thinking is on.
    /// </summary>
    public bool SamplingRemoved { get; init; }

    /// <summary>The model accepts <c>outputConfig.textFormat</c> (structured outputs). Unknown ids answer true so a new model works; Nova answers false (AWS model card for Nova 2 Lite lists structured outputs as not supported).</summary>
    public bool SupportsStructuredOutput { get; init; } = true;

    /// <summary>The model takes <c>reasoningConfig</c> in the additional request fields (Nova 2 models; effort low, medium or high).</summary>
    public bool NovaReasoning { get; init; }
}

/// <summary>
/// Facts about Bedrock model ids that the Converse API does not report, keyed by the id with any inference-profile prefix
/// (<c>us.</c>, <c>eu.</c>, <c>apac.</c>, <c>global.</c>, ...) and any ARN wrapper removed. Checked on 2026-11-25 against
/// the AWS Bedrock user guide pages for adaptive thinking
/// (https://docs.aws.amazon.com/bedrock/latest/userguide/claude-messages-adaptive-thinking.html), extended thinking,
/// the OutputConfig API reference and prompt caching
/// (https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-caching.html). An id the table does not recognise is sent
/// without model-specific fields, so a new model works until the table catches up.
/// </summary>
public static partial class BedrockModelRules
{
    private static readonly string[] ProfilePrefixes = ["us-gov", "us", "eu", "apac", "au", "jp", "ca", "global"];

    /// <summary>The model id without ARN wrapper and inference-profile prefix; an opaque application profile ARN is returned as is.</summary>
    public static string Normalize(string? modelId)
    {
        var id = modelId?.Trim() ?? string.Empty;
        var slash = id.LastIndexOf('/');
        if (id.StartsWith("arn:", StringComparison.OrdinalIgnoreCase))
        {
            if (id.Contains(":application-inference-profile/", StringComparison.OrdinalIgnoreCase)) return id;
            if (slash >= 0) id = id[(slash + 1)..];
        }

        foreach (var prefix in ProfilePrefixes)
        {
            if (id.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase))
            {
                id = id[(prefix.Length + 1)..];
                break;
            }
        }

        return id.ToLowerInvariant();
    }

    /// <summary>True when the id is an application inference profile ARN, whose underlying model cannot be read from the id.</summary>
    public static bool IsOpaqueArn(string? modelId) => modelId?.Contains(":application-inference-profile/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Returns the profile of a model id: Nova and recognised Claude ids get their known capabilities, any other id (another vendor, an opaque ARN) an empty profile so no model-specific field is sent.</summary>
    /// <param name="modelId">Model id, inference-profile id or ARN; may be <see langword="null"/>.</param>
    /// <returns>The profile; never <see langword="null"/>.</returns>
    public static BedrockModelProfile For(string? modelId)
    {
        var id = Normalize(modelId);
        if (id.StartsWith("amazon.nova", StringComparison.Ordinal))
        {
            // Nova (2 Lite, Pro, Lite, Micro): system and messages checkpoints, five minutes, no tool checkpoints.
            // Structured outputs are not offered (Nova 2 Lite model card); reasoning exists on Nova 2 only.
            return new BedrockModelProfile
            {
                IsNova = true,
                SupportsCaching = true,
                MinimumCacheableTokens = 1000,
                SupportsStructuredOutput = false,
                NovaReasoning = id.StartsWith("amazon.nova-2", StringComparison.Ordinal)
            };
        }

        if (!id.StartsWith("anthropic.", StringComparison.Ordinal))
        {
            return new BedrockModelProfile();
        }

        var name = id["anthropic.".Length..];
        string family;
        int major;
        int minor = 0;
        var modern = ModernClaude().Match(name);
        if (modern.Success)
        {
            family = modern.Groups["family"].Value;
            major = int.Parse(modern.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (modern.Groups["minor"].Success) minor = int.Parse(modern.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (LegacyClaude().Match(name) is { Success: true } legacy)
        {
            family = legacy.Groups["family"].Value;
            major = int.Parse(legacy.Groups["major"].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (legacy.Groups["minor"].Success) minor = int.Parse(legacy.Groups["minor"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            return new BedrockModelProfile();
        }

        var version = major * 100 + minor;
        var claude5 = major >= 5;
        var style = claude5 || version >= 407
            ? BedrockThinkingStyle.Adaptive
            : version == 406 ? BedrockThinkingStyle.BudgetOrAdaptive : BedrockThinkingStyle.Budget;

        var off = BedrockThinkingOff.Omit;
        if (style is BedrockThinkingStyle.Adaptive or BedrockThinkingStyle.BudgetOrAdaptive)
        {
            off = family switch
            {
                "fable" or "mythos" => BedrockThinkingOff.Impossible,
                "opus" when claude5 && minor >= 5 => BedrockThinkingOff.Impossible,
                "sonnet" when claude5 && minor == 5 => BedrockThinkingOff.BetweenTools,
                "sonnet" when claude5 && minor >= 6 => BedrockThinkingOff.Impossible,
                _ => BedrockThinkingOff.Disabled
            };
        }

        var effort = new HashSet<string>(StringComparer.Ordinal);
        if (style != BedrockThinkingStyle.Budget)
        {
            effort.UnionWith(["low", "medium", "high", "max"]);
            if (version >= 407) effort.Add("xhigh");
        }

        // Prompt caching table (AWS user guide, "Supported models"): Claude 4.5 and later list 5m and 1h; Sonnet 4.5 and older
        // Claude models are not in it, so they get five-minute checkpoints and no TTL field.
        var listed = version >= 405 && !(family == "sonnet" && version == 405);
        int? minimum = null;
        if (listed)
        {
            minimum = claude5 && !(family == "sonnet" && minor == 0) ? 512 : family switch
            {
                "sonnet" => 1024,
                "opus" when version == 408 => 1024,
                _ => 4096
            };
        }

        return new BedrockModelProfile
        {
            IsClaude = true,
            Family = family,
            Major = major,
            Minor = minor,
            ThinkingStyle = style,
            ThinkingOff = off,
            ThinkingByDefault = claude5,
            ForcedToolChoiceRejected = claude5 && (family is "fable" or "mythos" || (family is "opus" or "sonnet" && minor >= 5)),
            EffortLevels = effort,
            SupportsCaching = true,
            SupportsCacheTtl1h = listed,
            SupportsCachePointInTools = true,
            MinimumCacheableTokens = minimum,
            SingleSamplingParameter = version >= 405,
            SamplingRemoved = claude5 || version >= 407
        };
    }

    [GeneratedRegex(@"^claude-(?<family>opus|sonnet|haiku|fable|mythos)-(?<major>\d+)(?:-(?<minor>\d{1,2}))?(?=-|:|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ModernClaude();

    [GeneratedRegex(@"^claude-(?<major>3)(?:-(?<minor>\d))?-(?<family>opus|sonnet|haiku)(?=-|:|$)", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyClaude();
}
