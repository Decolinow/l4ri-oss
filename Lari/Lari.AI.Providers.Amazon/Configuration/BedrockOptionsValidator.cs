using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Amazon.Configuration;

/// <summary>Validates <see cref="BedrockOptions"/>: required Region and ModelId, paired credentials and guardrail settings, one authentication method, and the allowed values of the choice settings. All violations are reported together.</summary>
public sealed class BedrockOptionsValidator : IValidateOptions<BedrockOptions>
{
    /// <summary>Allowed <see cref="BedrockOptions.ReasoningStyle"/> values.</summary>
    public static readonly IReadOnlyList<string> ReasoningStyles = ["Auto", "Adaptive", "Budget", "None"];
    /// <summary>Allowed <see cref="BedrockOptions.ForcedToolChoicePolicy"/> values.</summary>
    public static readonly IReadOnlyList<string> ForcedToolChoicePolicies = ["Fail", "Auto"];
    /// <summary>Allowed <see cref="BedrockOptions.RetryMode"/> values.</summary>
    public static readonly IReadOnlyList<string> RetryModes = ["Standard", "Adaptive"];
    /// <summary>Allowed <see cref="BedrockOptions.DefaultEffort"/> values.</summary>
    public static readonly IReadOnlyList<string> Efforts = ["low", "medium", "high", "xhigh", "max"];
    /// <summary>Allowed <see cref="BedrockOptions.ServiceTier"/> values.</summary>
    public static readonly IReadOnlyList<string> ServiceTiers = ["default", "flex", "priority", "reserved"];
    /// <summary>Allowed <see cref="BedrockOptions.Latency"/> values.</summary>
    public static readonly IReadOnlyList<string> Latencies = ["standard", "optimized"];
    /// <summary>Allowed <see cref="BedrockOptions.GuardrailTrace"/> values.</summary>
    public static readonly IReadOnlyList<string> GuardrailTraces = ["enabled", "enabled_full", "disabled"];
    /// <summary>Allowed <see cref="BedrockOptions.GuardrailStreamProcessingMode"/> values.</summary>
    public static readonly IReadOnlyList<string> GuardrailStreamModes = ["sync", "async"];

    /// <summary>Collects every violation and returns them joined in one failure message, or success when there is none. The choice settings are compared case-sensitively.</summary>
    /// <param name="name">Options instance name (unused).</param>
    /// <param name="options">Options to validate.</param>
    /// <returns>The validation result.</returns>
    public ValidateOptionsResult Validate(string? name, BedrockOptions options)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(options.Region))
        {
            errors.Add("Region is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ModelId))
        {
            errors.Add("ModelId is required.");
        }

        var hasAccessKey = !string.IsNullOrWhiteSpace(options.AccessKey);
        var hasSecretKey = !string.IsNullOrWhiteSpace(options.SecretKey);
        if (hasAccessKey != hasSecretKey)
        {
            errors.Add("AccessKey and SecretKey must be provided together.");
        }

        if (!string.IsNullOrWhiteSpace(options.SessionToken) && !(hasAccessKey && hasSecretKey))
        {
            errors.Add("SessionToken requires AccessKey and SecretKey.");
        }

        if (!string.IsNullOrWhiteSpace(options.ApiKey) && (hasAccessKey || hasSecretKey || !string.IsNullOrWhiteSpace(options.ProfileName)))
        {
            errors.Add("ApiKey (a Bedrock API key) cannot be combined with AccessKey, SecretKey or ProfileName: pick one way to authenticate.");
        }

        var hasGuardrailId = !string.IsNullOrWhiteSpace(options.GuardrailId);
        var hasGuardrailVersion = !string.IsNullOrWhiteSpace(options.GuardrailVersion);
        if (hasGuardrailId != hasGuardrailVersion)
        {
            errors.Add("GuardrailId and GuardrailVersion must be provided together.");
        }

        if (options.MaxRetries is < 0)
        {
            errors.Add("MaxRetries cannot be negative.");
        }

        if (options.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            errors.Add("Timeout must be greater than zero.");
        }

        if (options.CacheTtl is not ("5m" or "1h"))
        {
            errors.Add("CacheTtl must be 5m or 1h.");
        }

        CheckChoice(errors, nameof(options.ReasoningStyle), options.ReasoningStyle, ReasoningStyles, caseSensitive: true);
        CheckChoice(errors, nameof(options.ForcedToolChoicePolicy), options.ForcedToolChoicePolicy, ForcedToolChoicePolicies, caseSensitive: true);
        CheckChoice(errors, nameof(options.RetryMode), options.RetryMode, RetryModes, caseSensitive: true);
        CheckChoice(errors, nameof(options.DefaultEffort), options.DefaultEffort, Efforts, caseSensitive: true, allowEmpty: true);
        CheckChoice(errors, nameof(options.ServiceTier), options.ServiceTier, ServiceTiers, caseSensitive: true, allowEmpty: true);
        CheckChoice(errors, nameof(options.Latency), options.Latency, Latencies, caseSensitive: true, allowEmpty: true);
        CheckChoice(errors, nameof(options.GuardrailTrace), options.GuardrailTrace, GuardrailTraces, caseSensitive: true, allowEmpty: true);
        CheckChoice(errors, nameof(options.GuardrailStreamProcessingMode), options.GuardrailStreamProcessingMode, GuardrailStreamModes, caseSensitive: true, allowEmpty: true);

        foreach (var beta in BedrockOptionsReader.SplitBeta(options.AnthropicBeta))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(beta, "^[A-Za-z0-9._-]{3,80}$"))
            {
                errors.Add($"AnthropicBeta value '{beta}' is not a beta header value.");
            }
        }

        return errors.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(string.Join(" ", errors));
    }

    private static void CheckChoice(List<string> errors, string name, string? value, IReadOnlyList<string> allowed, bool caseSensitive, bool allowEmpty = false)
    {
        if (string.IsNullOrEmpty(value))
        {
            if (!allowEmpty) errors.Add($"{name} is required.");
            return;
        }

        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!allowed.Any(item => item.Equals(value, comparison)))
        {
            errors.Add($"{name} must be one of {string.Join(", ", allowed)}.");
        }
    }
}
