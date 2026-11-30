using System.Text.RegularExpressions;

namespace Lari.AI.Social.Meta.Infrastructure;

/// <summary>Normalises a configured Graph API version so it can be placed safely in a request path.</summary>
internal static partial class GraphApiVersion
{
    /// <summary>Returns <c>v{major}.{minor}</c> for <c>v27.0</c> or <c>27.0</c>, or null when the value is not a version.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V'))
        {
            trimmed = trimmed[1..];
        }

        return VersionPattern().IsMatch(trimmed) ? "v" + trimmed : null;
    }

    [GeneratedRegex(@"^\d{1,3}\.\d{1,2}$")]
    private static partial Regex VersionPattern();
}
