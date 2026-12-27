using System.Text.RegularExpressions;

namespace Lari.AI.Channels.Alexa;

/// <summary>Reads a spoken linking code, so that it is handled here and never reaches a model.</summary>
internal static partial class AlexaVoiceCode
{
    /// <summary>The digits of "meu código é 123456", or null when the text is not a code.</summary>
    public static string? FromQuery(string query)
        => Phrase().Match(query.Trim()) is { Success: true } match ? Digits(match.Groups[1].Value) : null;

    public static string Digits(string value) => string.Concat(value.Where(char.IsAsciiDigit));

    [GeneratedRegex(@"^(?:o )?(?:meu )?c[oó]digo(?: é| e| eh)?:? *([\d][\d .\-]*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Phrase();
}
