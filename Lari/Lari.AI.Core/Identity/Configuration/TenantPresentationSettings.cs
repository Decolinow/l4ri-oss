using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Identity.Configuration;

/// <summary>
/// Tenant-level presentation settings: the locale used to format numbers and
/// dates, the optional ISO 4217 currency used to format money, and the IANA
/// time zone used to render instants. Instances built through
/// <see cref="Create"/> or <see cref="TryCreate"/> are validated and
/// normalised; the parameterless constructor yields the defaults.
/// </summary>
public sealed record TenantPresentationSettings
{
    /// <summary>Locale used when none is set: <c>en-US</c>.</summary>
    public const string DefaultLocale = "en-US";
    /// <summary>Time zone used when none is set: <c>UTC</c>.</summary>
    public const string DefaultTimeZone = "UTC";

    private static readonly Regex LocaleShape = new(
        "^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>BCP-47 language tag such as <c>en-US</c> or <c>pt-BR</c>.</summary>
    public string Locale { get; init; } = DefaultLocale;

    /// <summary>ISO 4217 alphabetic code such as <c>BRL</c>; null when the tenant has none.</summary>
    public string? Currency { get; init; }

    /// <summary>IANA time zone id such as <c>America/Sao_Paulo</c>.</summary>
    public string TimeZone { get; init; } = DefaultTimeZone;

    /// <summary>
    /// Validates and normalises the values. A missing locale or time zone
    /// falls back to its default and a missing currency stays unset.
    /// </summary>
    /// <exception cref="ArgumentException">A value is not valid; the message names the field.</exception>
    public static TenantPresentationSettings Create(string? locale, string? currency, string? timeZone)
        => TryCreate(locale, currency, timeZone, out var settings, out var error)
            ? settings
            : throw new ArgumentException(error);

    /// <summary>
    /// Validates and normalises the values like <see cref="Create"/> but reports failure through <paramref name="error"/> instead of throwing.
    /// </summary>
    public static bool TryCreate(
        string? locale,
        string? currency,
        string? timeZone,
        [NotNullWhen(true)] out TenantPresentationSettings? settings,
        [NotNullWhen(false)] out string? error)
    {
        settings = null;

        if (!TryNormalizeLocale(locale, out var normalizedLocale))
        {
            error = $"Locale '{locale}' is not a valid BCP-47 language tag (for example en-US or pt-BR).";
            return false;
        }

        if (!TryNormalizeCurrency(currency, out var normalizedCurrency))
        {
            error = $"Currency '{currency}' is not a known ISO 4217 code (for example USD or BRL).";
            return false;
        }

        if (!TryNormalizeTimeZone(timeZone, out var normalizedTimeZone))
        {
            error = $"Time zone '{timeZone}' is not a known IANA time zone id (for example America/Sao_Paulo or UTC).";
            return false;
        }

        settings = new TenantPresentationSettings
        {
            Locale = normalizedLocale,
            Currency = normalizedCurrency,
            TimeZone = normalizedTimeZone
        };
        error = null;
        return true;
    }

    private static bool TryNormalizeLocale(string? value, out string normalized)
    {
        normalized = DefaultLocale;
        if (value is null)
        {
            return true;
        }

        var trimmed = value.Trim();
        if (!LocaleShape.IsMatch(trimmed))
        {
            return false;
        }

        var parts = trimmed.Split('-');
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            parts[index] = index == 0
                ? part.ToLowerInvariant()
                : part.Length == 4 && char.IsLetter(part[0]) && part.All(char.IsLetter)
                    ? char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant()
                    : part.Length == 2 && part.All(char.IsLetter)
                        ? part.ToUpperInvariant()
                        : part.ToLowerInvariant();
        }

        var candidate = string.Join('-', parts);
        try
        {
            _ = CultureInfo.GetCultureInfo(candidate, predefinedOnly: true);
        }
        catch (CultureNotFoundException)
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static bool TryNormalizeCurrency(string? value, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var candidate = value.Trim().ToUpperInvariant();
        if (candidate.Length != 3
            || !candidate.All(character => character is >= 'A' and <= 'Z')
            || !Iso4217Codes.Contains(candidate))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static bool TryNormalizeTimeZone(string? value, out string normalized)
    {
        normalized = DefaultTimeZone;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var candidate = value.Trim();
        if (candidate.Contains("..", StringComparison.Ordinal)
            || candidate.Any(character => !(char.IsLetterOrDigit(character)
                || character is '/' or '_' or '-' or '+')))
        {
            return false;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(candidate);
        }
        catch (Exception exception)
            when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static readonly HashSet<string> Iso4217Codes = new(StringComparer.Ordinal)
    {
        "AED", "AFN", "ALL", "AMD", "ANG", "AOA", "ARS", "AUD", "AWG", "AZN",
        "BAM", "BBD", "BDT", "BGN", "BHD", "BIF", "BMD", "BND", "BOB", "BRL",
        "BSD", "BTN", "BWP", "BYN", "BZD", "CAD", "CDF", "CHF", "CLP", "CNY",
        "COP", "CRC", "CUP", "CVE", "CZK", "DJF", "DKK", "DOP", "DZD", "EGP",
        "ERN", "ETB", "EUR", "FJD", "FKP", "GBP", "GEL", "GHS", "GIP", "GMD",
        "GNF", "GTQ", "GYD", "HKD", "HNL", "HTG", "HUF", "IDR", "ILS", "INR",
        "IQD", "IRR", "ISK", "JMD", "JOD", "JPY", "KES", "KGS", "KHR", "KMF",
        "KPW", "KRW", "KWD", "KYD", "KZT", "LAK", "LBP", "LKR", "LRD", "LSL",
        "LYD", "MAD", "MDL", "MGA", "MKD", "MMK", "MNT", "MOP", "MRU", "MUR",
        "MVR", "MWK", "MXN", "MYR", "MZN", "NAD", "NGN", "NIO", "NOK", "NPR",
        "NZD", "OMR", "PAB", "PEN", "PGK", "PHP", "PKR", "PLN", "PYG", "QAR",
        "RON", "RSD", "RUB", "RWF", "SAR", "SBD", "SCR", "SDG", "SEK", "SGD",
        "SHP", "SLE", "SOS", "SRD", "SSP", "STN", "SVC", "SYP", "SZL", "THB",
        "TJS", "TMT", "TND", "TOP", "TRY", "TTD", "TWD", "TZS", "UAH", "UGX",
        "USD", "UYU", "UZS", "VES", "VND", "VUV", "WST", "XAF", "XCD", "XOF",
        "XPF", "YER", "ZAR", "ZMW", "ZWL"
    };
}
