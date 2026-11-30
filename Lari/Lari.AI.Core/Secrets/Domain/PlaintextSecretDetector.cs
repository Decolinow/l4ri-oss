using System.Text.RegularExpressions;

namespace Lari.AI.Core.Secrets.Domain;

/// <summary>
/// Detects values that look like API keys or tokens, so they are not stored in places meant for references to secrets.
/// </summary>
public static partial class PlaintextSecretDetector
{
    private static readonly (string Label, Regex Pattern)[] KnownPatterns =
    [
        ("OpenAI-style / compatible API key", OpenAiKeyPattern()),
        ("AWS Access Key ID", AwsAccessKeyPattern()),
        ("Google API key", GoogleApiKeyPattern()),
        ("GitHub token", GitHubTokenPattern()),
        ("Slack token", SlackTokenPattern()),
        ("JSON Web Token", JwtPattern())
    ];

    /// <summary>
    /// Returns the name of the kind of secret the value looks like (an OpenAI-style API key, an AWS access key id, a Google API key, a GitHub token, a Slack token or a JSON Web Token), or <c>null</c> when none matches.
    /// </summary>
    public static string? Detect(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        foreach (var (label, pattern) in KnownPatterns)
        {
            if (pattern.IsMatch(value))
            {
                return label;
            }
        }

        return null;
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> naming the first field whose value looks like a plaintext secret.
    /// </summary>
    public static void EnsureNoPlaintextSecrets(IEnumerable<(string Field, string? Value)> fields)
    {
        foreach (var (field, value) in fields)
        {
            var match = Detect(value);
            if (match is not null)
            {
                throw new ArgumentException(
                    $"The field '{field}' appears to contain a plaintext secret ({match}). "
                    + "Store the value in Secrets and reference it with ${{secret:key}} instead of the actual value.");
            }
        }
    }

    [GeneratedRegex("sk-[A-Za-z0-9]{20,}", RegexOptions.CultureInvariant)]
    private static partial Regex OpenAiKeyPattern();

    [GeneratedRegex("AKIA[0-9A-Z]{16}", RegexOptions.CultureInvariant)]
    private static partial Regex AwsAccessKeyPattern();

    [GeneratedRegex(@"AIza[0-9A-Za-z\-_]{35}", RegexOptions.CultureInvariant)]
    private static partial Regex GoogleApiKeyPattern();

    [GeneratedRegex("gh[pousr]_[A-Za-z0-9]{36,}", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubTokenPattern();

    [GeneratedRegex("xox[baprs]-[A-Za-z0-9-]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex SlackTokenPattern();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{5,}", RegexOptions.CultureInvariant)]
    private static partial Regex JwtPattern();
}
