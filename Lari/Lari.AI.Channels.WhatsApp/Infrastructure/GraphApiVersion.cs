using System.Text.RegularExpressions;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>Normalizes a configured Graph API version so it can be placed safely in a request path.</summary>
internal static partial class GraphApiVersion
{
    /// <summary>Returns <c>v{major}.{minor}</c> for <c>v23.0</c> or <c>23.0</c>, or null when the value is not a version.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed[0] is 'v' or 'V')
        {
            trimmed = trimmed[1..];
        }

        return VersionPattern().IsMatch(trimmed) ? "v" + trimmed : null;
    }

    /// <summary>
    /// Returns the normalized version, or throws <see cref="InvalidOperationException"/> before any request is built. The
    /// configured value is not echoed, because a value that is not a version may be anything.
    /// </summary>
    public static string Require(string? value)
        => Normalize(value)
            ?? throw new InvalidOperationException(
                "The WhatsApp GraphApiVersion is not a valid Graph API version; use a value such as v23.0 or 23.0.");

    [GeneratedRegex(@"^\d{1,3}\.\d{1,2}$")]
    private static partial Regex VersionPattern();
}
