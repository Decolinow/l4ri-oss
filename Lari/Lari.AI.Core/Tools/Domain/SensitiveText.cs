using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// Masking and bounding of tool arguments and results before they are shown to a person or stored for display. It is a safety net
/// on top of the rule that secrets are never put in an argument: the values of fields whose name looks sensitive are masked, and
/// text that looks like a bearer token, an API key or a <c>name=value</c> credential is replaced.
/// </summary>
public static partial class SensitiveText
{
    /// <summary>The text that replaces a masked value.</summary>
    public const string Mask = "***";
    /// <summary>Default longest summary, in characters.</summary>
    public const int DefaultMaxSummaryLength = 400;
    private const int MaxValueLength = 80;

    // A name is split into words ("apiKey", "X-Api-Key", "DB_PASSWORD" and "sasToken" each become their words) and a word is matched
    // whole, so that "passage", "bypass", "keyword", "spinner" and "author" are not taken for secrets.
    [GeneratedRegex(@"[^A-Za-z0-9]+|(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex NameWordBoundary();

    private static readonly HashSet<string> SensitiveWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "pass", "password", "passwords", "passwd", "pwd", "passphrase", "secret", "secrets", "token", "tokens", "apikey", "accesskey",
        "accountkey", "privatekey", "secretkey", "sharedaccesskey", "authorization", "auth", "credential", "credentials", "cookie",
        "cookies", "bearer", "signature", "connectionstring", "dsn", "sas", "otp", "pin", "ssn", "cvv", "cvc",
    };

    // "key" alone is an ordinary word (a cache key, a map key, a header name), so it counts only after a word that makes it a secret.
    private static readonly HashSet<string> KeyQualifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "api", "access", "account", "private", "secret", "signing", "encryption", "auth", "license", "licence", "master", "ssh", "shared",
    };

    // "name": "value" with a sensitive name, in JSON text.
    [GeneratedRegex("""("([^"\\]{1,128})"\s*:\s*)("(?:[^"\\]|\\.)*"|[^,}\]\s]+)""")]
    private static partial Regex JsonPair();

    // name=value or name: value with a sensitive name, in plain text.
    [GeneratedRegex(@"\b((?:pass(?:word|wd)?|pwd|secret|token|api[-_]?key|account[-_]?key|shared[-_]?access[-_]?key|authorization|auth|credential|private[-_]?key|signature|dsn|otp|ssn)\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;&]+)", RegexOptions.IgnoreCase)]
    private static partial Regex PlainSensitivePair();

    [GeneratedRegex(@"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{8,}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"\b(?:sk|pk|rk)-[A-Za-z0-9_-]{8,}")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex JwtPattern();

    /// <summary>Whether a field name looks like it holds a secret (a password, a token, a key, a connection string, a cookie).</summary>
    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var words = NameWordBoundary().Split(name).Where(word => word.Length > 0).ToArray();
        for (var index = 0; index < words.Length; index++)
        {
            var word = words[index];
            if (SensitiveWords.Contains(word))
            {
                return true;
            }

            if (index > 0 && word.Equals("key", StringComparison.OrdinalIgnoreCase) && KeyQualifiers.Contains(words[index - 1]))
            {
                return true;
            }

            if (index > 0 && word.Equals("string", StringComparison.OrdinalIgnoreCase)
                && words[index - 1].Equals("connection", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A one-line <c>name=value</c> summary of a call's JSON arguments. Values of fields whose name looks sensitive are masked, long
    /// values and nested documents are cut, and the whole summary is bounded; a document that is not an object is not echoed.
    /// </summary>
    public static string? SummarizeArguments(string? argumentsJson, int maxLength = DefaultMaxSummaryLength)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson);
        }
        catch (JsonException)
        {
            return "(arguments not shown)";
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "(arguments not shown)";
            }

            var text = new StringBuilder();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (text.Length > 0)
                {
                    text.Append(", ");
                }

                text.Append(property.Name).Append('=');
                text.Append(IsSensitiveName(property.Name) ? Mask : ValueText(property.Value));
                if (text.Length >= maxLength)
                {
                    return RedactSecrets(text.ToString(0, maxLength)) + "…";
                }
            }

            return text.Length == 0 ? "(no arguments)" : RedactSecrets(text.ToString());
        }
    }

    /// <summary>
    /// Masks credentials in free text (a tool result, an error): values of sensitive-looking names, bearer tokens, API-key shaped
    /// strings and JWTs. It does not recognise every secret; it is the last line of defence, not the first.
    /// </summary>
    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Control characters go first: a NUL in a result or an error is rejected by a PostgreSQL JSONB column and would lose the record.
        text = StripControlCharacters(text)!;

        // Tokens by shape first: "Authorization: Bearer abc" must lose the token, not just the word after the colon.
        text = BearerToken().Replace(text, "Bearer " + Mask);
        text = KeyPattern().Replace(text, Mask);
        text = JwtPattern().Replace(text, Mask);
        text = JsonPair().Replace(text, match => IsSensitiveName(match.Groups[2].Value)
            ? match.Groups[1].Value + "\"" + Mask + "\""
            : match.Value);
        text = PlainSensitivePair().Replace(text, match => match.Groups[1].Value + Mask);
        return text;
    }

    /// <summary>
    /// Drops the control characters U+0000 to U+001F except tab, line feed and carriage return (a text store such as a PostgreSQL JSONB
    /// column rejects U+0000, and the others carry no meaning in stored text) and replaces an unpaired surrogate, which no UTF-8 store
    /// can hold, with U+FFFD. A text without any of them is returned as it is, without a copy.
    /// </summary>
    public static string? StripControlCharacters(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var clean = true;
        for (var index = 0; index < text.Length && clean; index++)
        {
            clean = !NeedsCleaning(text, index);
        }

        if (clean)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsHighSurrogate(character) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                builder.Append(character).Append(text[++index]);
            }
            else if (char.IsSurrogate(character))
            {
                builder.Append('�');
            }
            else if (!IsDroppedControl(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static bool IsDroppedControl(char character) => character < ' ' && character is not ('\t' or '\n' or '\r');

    private static bool NeedsCleaning(string text, int index)
    {
        var character = text[index];
        if (IsDroppedControl(character))
        {
            return true;
        }

        if (char.IsHighSurrogate(character))
        {
            return index + 1 >= text.Length || !char.IsLowSurrogate(text[index + 1]);
        }

        return char.IsLowSurrogate(character) && (index == 0 || !char.IsHighSurrogate(text[index - 1]));
    }

    /// <summary>Redacts <paramref name="text"/> and cuts it to <paramref name="maxCharacters"/>; <c>truncated</c> says whether anything was cut.</summary>
    public static (string Text, bool Truncated) RedactAndCap(string? text, int maxCharacters)
    {
        var redacted = RedactSecrets(text);
        if (maxCharacters <= 0 || redacted.Length <= maxCharacters)
        {
            return (redacted, false);
        }

        // The cut must not leave half a surrogate pair at the end.
        var length = char.IsHighSurrogate(redacted[maxCharacters - 1]) ? maxCharacters - 1 : maxCharacters;
        return (redacted[..length], true);
    }

    private static string ValueText(JsonElement value)
    {
        var raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Object => "{…}",
            JsonValueKind.Array => $"[{value.GetArrayLength()} items]",
            JsonValueKind.Null => "null",
            _ => value.GetRawText()
        };
        raw = raw.ReplaceLineEndings(" ");
        return raw.Length <= MaxValueLength ? raw : raw[..MaxValueLength] + "…";
    }
}
