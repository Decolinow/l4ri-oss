using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Prepares a CLI's stderr tail for the host log: secrets the attempt could have echoed are replaced, control characters are
/// removed and only the last part is kept. The result is meant for a warning log line after a failed attempt, never for a run
/// event or for the user.
/// </summary>
public static partial class CliDiagnosticScrubber
{
    private const string Redacted = "[redacted]";

    [GeneratedRegex(@"(?i)bearer\s+\S+")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"sk-[A-Za-z0-9_-]{8,}")]
    private static partial Regex KeyPattern();

    /// <summary>
    /// Removes the values of <paramref name="environment"/> from the text, so secrets do not reach logs or errors, and cuts the result to <paramref name="maxCharacters"/> characters.
    /// </summary>
    public static string Scrub(string text, IReadOnlyDictionary<string, string> environment, int maxCharacters = 2000)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(environment);
        // Secrets go first, on the whole text: cutting first could leave the end of a secret behind.
        var secrets = environment.Values.Where(value => value.Length >= 8).ToList();
        // Custom headers are "Name: Value" lines; a CLI may echo the value alone.
        if (environment.TryGetValue("ANTHROPIC_CUSTOM_HEADERS", out var headers))
            secrets.AddRange(headers.Split('\n').Select(line => line.IndexOf(':') is var colon and > 0 ? line[(colon + 1)..].Trim() : string.Empty).Where(value => value.Length >= 8));
        foreach (var value in secrets.OrderByDescending(value => value.Length))
            text = text.Replace(value, Redacted, StringComparison.Ordinal);
        text = BearerToken().Replace(text, Redacted);
        text = KeyPattern().Replace(text, Redacted);

        var clean = new StringBuilder(text.Length);
        foreach (var character in text)
            clean.Append(char.IsControl(character) && character != '\n' ? ' ' : character);
        return clean.Length <= maxCharacters ? clean.ToString() : clean.ToString(clean.Length - maxCharacters, maxCharacters);
    }
}
