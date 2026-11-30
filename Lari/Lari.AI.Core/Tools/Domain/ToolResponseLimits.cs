namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// Shared safety envelope for values returned to an agent. This is a
/// character budget, not a token count; it is deliberately conservative and
/// applies before a tool result is appended to the next model request.
/// </summary>
public static class ToolResponseLimits
{
    /// <summary>Default most lines of a result kept inline.</summary>
    public const int DefaultMaxLines = 200;
    /// <summary>Default most characters of a result kept inline.</summary>
    public const int DefaultMaxCharacters = 16_000;
    /// <summary>Most characters of a tool discovery listing.</summary>
    public const int DiscoveryMaxCharacters = 12_000;

    /// <summary>
    /// Counts the lines of the text; a trailing line break does not start a new line, and null or empty text has none.
    /// </summary>
    public static int CountLogicalLines(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines.Length - 1 : lines.Length;
    }

    /// <summary>
    /// Cuts the text to at most <paramref name="maxCharacters"/> characters (never below 256) and appends a note when it was cut. A null value is treated as empty text.
    /// </summary>
    public static string Bound(string? value, int maxCharacters = DefaultMaxCharacters)
    {
        var text = value ?? string.Empty;
        var limit = Math.Max(256, maxCharacters);
        return text.Length <= limit
            ? text
            : $"{text[..limit]}\n[tool response truncated at {limit} characters; request a narrower query or page.]";
    }
}
