using System.Text.RegularExpressions;

namespace Lari.AI.Channels.Alexa;

/// <summary>
/// Reads "turn on" and "turn off" commands said as one short sentence. The rest of the sentence has to be the name of an entity, so
/// a sentence that says more than that matches nothing and goes to the agent.
/// </summary>
internal static partial class AlexaShortcutResolver
{
    public static (string Action, string Name)? Parse(string query)
    {
        var match = Command().Match(query.Trim());
        if (!match.Success)
        {
            return null;
        }

        var verb = match.Groups["verb"].Value;
        var off = verb.StartsWith("apag", StringComparison.OrdinalIgnoreCase)
            || verb.StartsWith("deslig", StringComparison.OrdinalIgnoreCase);
        return (off ? "turn_off" : "turn_on", match.Groups["name"].Value);
    }

    [GeneratedRegex(
        @"^(?:por favor,?\s+)?(?<verb>liga|ligue|ligar|acende|acenda|acender|apaga|apague|apagar|desliga|desligue|desligar)\s+(?:(?:a|o)\s+)?(?<name>.+?)(?:,?\s+por favor)?[.!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Command();
}
