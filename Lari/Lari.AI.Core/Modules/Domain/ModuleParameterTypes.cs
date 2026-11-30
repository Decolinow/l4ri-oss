using System.Globalization;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Modules.Domain;

/// <summary>
/// Resolves the effective <see cref="ModuleParameterType"/> of a parameter and validates a value against it.
/// A descriptor that declares no type keeps working: the type is inferred conservatively from the secret flag and the
/// declared default, and anything else stays free text.
/// </summary>
public static partial class ModuleParameterTypes
{
    private static readonly string[] AllowedSchemes = ["http", "https", "ws", "wss"];

    [GeneratedRegex("(Seconds|Ms|Minutes|Tokens|Retries|Attempts|Port|Count|Timeout|Limit|Dimension|Bytes)$", RegexOptions.IgnoreCase)]
    private static partial Regex NumericNameSuffix();

    /// <summary>The declared type, or the inferred one when the descriptor declares none.</summary>
    public static ModuleParameterType Resolve(ModuleParameterDefinition definition)
    {
        if (definition.IsSecret)
        {
            return ModuleParameterType.Secret;
        }

        if (definition.Type is { } declared)
        {
            return declared;
        }

        if (definition.AllowedValues is { Count: > 0 })
        {
            return ModuleParameterType.Enum;
        }

        var fallback = definition.DefaultValue;
        if (bool.TryParse(fallback, out _))
        {
            return ModuleParameterType.Bool;
        }

        if (definition.Name.EndsWith("Url", StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(fallback) || IsAllowedUrl(fallback)))
        {
            return ModuleParameterType.Url;
        }

        if (int.TryParse(fallback, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            && NumericNameSuffix().IsMatch(definition.Name))
        {
            return ModuleParameterType.Int;
        }

        return ModuleParameterType.String;
    }

    /// <summary>True when the descriptor declares the type (or fixed choices) itself, so the value can be enforced.</summary>
    public static bool IsDeclared(ModuleParameterDefinition definition)
        => !definition.IsSecret && (definition.Type is not null || definition.AllowedValues is { Count: > 0 });

    /// <summary>
    /// Returns an error message when <paramref name="value"/> does not fit the parameter, or <see langword="null"/>.
    /// An empty value clears the setting and is always accepted here. Only a declared type is enforced: a type that
    /// <see cref="Resolve"/> merely inferred is a hint for the UI and never rejects a value, so descriptors written
    /// before the metadata existed keep accepting what they accepted.
    /// </summary>
    public static string? Validate(ModuleParameterDefinition definition, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !IsDeclared(definition))
        {
            return null;
        }

        var text = value.Trim();
        var label = definition.DisplayName;
        switch (Resolve(definition))
        {
            case ModuleParameterType.Bool:
                return bool.TryParse(text, out _) ? null : $"{label} must be true or false.";
            case ModuleParameterType.Int:
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                {
                    return $"{label} must be a whole number.";
                }

                return CheckRange(definition, label, whole);
            case ModuleParameterType.Decimal:
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    return $"{label} must be a number.";
                }

                return CheckRange(definition, label, number);
            case ModuleParameterType.Enum:
                if (definition.AllowedValues is null
                    || definition.AllowedValues.Any(option => string.Equals(option.Value, text, StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                if (definition.AllowCustomValue)
                {
                    return CheckPattern(definition, label, text);
                }

                return $"{label} must be one of: {string.Join(", ", definition.AllowedValues.Select(option => option.Value))}.";
            case ModuleParameterType.String:
                return CheckPattern(definition, label, text);
            case ModuleParameterType.Url:
                return IsAllowedUrl(text) ? null : $"{label} must be an absolute http or https URL.";
            default:
                return null;
        }
    }

    private static string? CheckPattern(ModuleParameterDefinition definition, string label, string text)
    {
        if (string.IsNullOrEmpty(definition.ValidationPattern))
        {
            return null;
        }

        try
        {
            if (Regex.IsMatch(text, definition.ValidationPattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                return null;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // A pattern that cannot be evaluated in time rejects the value rather than hanging the request.
        }

        var allowed = definition.AllowedValues is { Count: > 0 }
            ? $" or one of: {string.Join(", ", definition.AllowedValues.Select(option => option.Value))}"
            : string.Empty;
        return $"{label} must use the format {definition.FormatHint ?? definition.ValidationPattern}{allowed}.";
    }

    private static string? CheckRange(ModuleParameterDefinition definition, string label, decimal number)
    {
        if (definition.Min is { } min && number < min)
        {
            return $"{label} must be at least {min.ToString(CultureInfo.InvariantCulture)}.";
        }

        if (definition.Max is { } max && number > max)
        {
            return $"{label} must be at most {max.ToString(CultureInfo.InvariantCulture)}.";
        }

        return null;
    }

    private static bool IsAllowedUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && AllowedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(uri.Host);
}
