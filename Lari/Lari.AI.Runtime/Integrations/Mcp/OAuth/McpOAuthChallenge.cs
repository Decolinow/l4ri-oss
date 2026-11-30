using System.Text;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>One challenge of a <c>WWW-Authenticate</c> header: the scheme and its parameters (names lower case).</summary>
public sealed record McpOAuthChallenge(string Scheme, IReadOnlyDictionary<string, string> Parameters)
{
    /// <summary>Longest header value that is parsed; a third party controls the text, so it is bounded.</summary>
    public const int MaxHeaderLength = 4 * 1024;

    /// <summary>The <c>resource_metadata</c> parameter of the challenge; <c>null</c> when absent.</summary>
    public string? ResourceMetadata => Parameter("resource_metadata");

    /// <summary>The <c>scope</c> parameter of the challenge; <c>null</c> when absent.</summary>
    public string? Scope => Parameter("scope");

    /// <summary>The <c>error</c> parameter of the challenge; <c>null</c> when absent.</summary>
    public string? Error => Parameter("error");

    /// <summary>The <c>error_description</c> parameter of the challenge; <c>null</c> when absent.</summary>
    public string? ErrorDescription => Parameter("error_description");

    /// <summary>Whether the scheme is <c>Bearer</c> (ignoring case).</summary>
    public bool IsBearer => Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase);

    private string? Parameter(string name) => Parameters.TryGetValue(name, out var value) ? value : null;

    /// <summary>
    /// Parses the values of the header. Tolerates several challenges in one value, quoted strings with escapes and unknown
    /// parameters. A value longer than <see cref="MaxHeaderLength"/> is ignored.
    /// </summary>
    public static IReadOnlyList<McpOAuthChallenge> Parse(IEnumerable<string>? headerValues)
    {
        var result = new List<McpOAuthChallenge>();
        foreach (var value in headerValues ?? [])
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > MaxHeaderLength)
            {
                continue;
            }

            ParseValue(value, result);
        }

        return result;
    }

    /// <summary>The first Bearer challenge, or <c>null</c>.</summary>
    public static McpOAuthChallenge? FirstBearer(IEnumerable<string>? headerValues)
        => Parse(headerValues).FirstOrDefault(challenge => challenge.IsBearer);

    private static void ParseValue(string text, List<McpOAuthChallenge> result)
    {
        var position = 0;
        string? scheme = null;
        Dictionary<string, string>? parameters = null;

        void Flush()
        {
            if (scheme is not null)
            {
                result.Add(new McpOAuthChallenge(scheme, parameters ?? []));
            }
        }

        while (position < text.Length)
        {
            while (position < text.Length && (char.IsWhiteSpace(text[position]) || text[position] == ','))
            {
                position++;
            }

            if (position >= text.Length)
            {
                break;
            }

            var start = position;
            while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] != '=' && text[position] != ',')
            {
                position++;
            }

            var token = text[start..position];
            var after = position;
            while (after < text.Length && char.IsWhiteSpace(text[after]))
            {
                after++;
            }

            if (after < text.Length && text[after] == '=' && !(after + 1 < text.Length && text[after + 1] == '=') && scheme is not null)
            {
                position = after + 1;
                while (position < text.Length && char.IsWhiteSpace(text[position]))
                {
                    position++;
                }

                string value;
                if (position < text.Length && text[position] == '"')
                {
                    position++;
                    var builder = new StringBuilder();
                    while (position < text.Length && text[position] != '"')
                    {
                        if (text[position] == '\\' && position + 1 < text.Length)
                        {
                            position++;
                        }

                        builder.Append(text[position]);
                        position++;
                    }

                    position++;
                    value = builder.ToString();
                }
                else
                {
                    var valueStart = position;
                    while (position < text.Length && text[position] != ',' && !char.IsWhiteSpace(text[position]))
                    {
                        position++;
                    }

                    value = text[valueStart..position];
                }

                parameters![token.ToLowerInvariant()] = value;
            }
            else if (token.Length > 0)
            {
                // A token that is not followed by "=" starts a new challenge (or is a token68 credential, which is harmless here).
                Flush();
                scheme = token;
                parameters = [];
            }
            else
            {
                position++;
            }
        }

        Flush();
    }
}
