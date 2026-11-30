using System.Globalization;

namespace Lari.AI.Core.Shared.Configuration;

/// <summary>
/// Parses and range-checks tuning values that a module reads from configuration (<c>Modules:{module}:{Name}</c> or an
/// environment variable). A value that is absent keeps the option default; a value that is present but malformed
/// becomes an out-of-range sentinel, so the option validator reports it by key instead of silently keeping the
/// default. Failure messages name the key and never carry a credential.
/// </summary>
public static class OptionValues
{
    /// <summary>The value a malformed number is parsed to. It is below every accepted range.</summary>
    public const int MalformedSentinel = -1;

    /// <summary>Parses an integer; null for an absent value, <see cref="MalformedSentinel"/> for a malformed one.</summary>
    public static int? ParseInt(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? null
            : int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : MalformedSentinel;

    /// <summary>Parses a 64-bit integer; null for an absent value, <see cref="MalformedSentinel"/> for a malformed one.</summary>
    public static long? ParseLong(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? null
            : long.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : MalformedSentinel;

    /// <summary>Parses a boolean; null for an absent value, false for a malformed one (the conservative setting).</summary>
    public static bool? ParseBool(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : bool.TryParse(raw.Trim(), out var parsed) && parsed;

    /// <summary>Adds a failure naming <paramref name="key"/> when <paramref name="value"/> is outside the inclusive range.</summary>
    public static void CheckRange(ICollection<string> failures, string key, long value, long min, long max)
    {
        ArgumentNullException.ThrowIfNull(failures);
        if (value < min || value > max)
        {
            failures.Add(string.Create(CultureInfo.InvariantCulture, $"{key} must be a whole number between {min} and {max}."));
        }
    }
}
