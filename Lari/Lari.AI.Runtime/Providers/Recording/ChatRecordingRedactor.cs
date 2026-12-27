using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Providers.Recording;

/// <summary>Options of <see cref="RecordingChatClient"/> and <see cref="ReplayChatClient"/>.</summary>
public sealed class ChatRecordingOptions
{
    /// <summary>
    /// Values that are secret but have no recognizable shape (a password the host knows, an internal token). Every
    /// occurrence is replaced before anything is written. Give the replay the same list, or it reports a divergence.
    /// </summary>
    public IList<string> KnownSecrets { get; } = [];

    /// <summary>A further scrubbing step applied to every string after the built-in rules, for example for personal data.</summary>
    public Func<string, string>? Redact { get; set; }
}

/// <summary>
/// Masks secrets in the JSON of a recording: values under secret-bearing property names, known secret values and
/// strings that look like keys, tokens, credentials, private keys or payment card numbers. Text that holds JSON (a tool
/// result, for example) is scrubbed field by field. It is a best effort: read a recording before committing it.
/// </summary>
internal static partial class ChatRecordingRedactor
{
    internal const string Marker = "[redacted]";

    public static JsonNode? Scrub(JsonNode? node, ChatRecordingOptions options) => Scrub(node, options, secret: false);

    /// <summary>A short stable stand-in for binary content in the request snapshot.</summary>
    internal static string Digest(string value)
        => "[data sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16] + "]";

    internal static bool IsBase64Data(string text)
        => text.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && text.Contains(";base64,", StringComparison.Ordinal);

    private static JsonNode? Scrub(JsonNode? node, ChatRecordingOptions options, bool secret)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (name, value) in obj)
                {
                    // An opaque continuation handle cannot be masked and still be read back, and a replay has no use for it.
                    if (name == "continuationToken")
                    {
                        continue;
                    }

                    // The type discriminator must stay readable.
                    copy[name] = name.StartsWith('$')
                        ? value?.DeepClone()
                        : Scrub(value, options, secret || IsSecretName(name));
                }

                return copy;
            case JsonArray array:
                return new JsonArray(array.Select(item => Scrub(item, options, secret)).ToArray());
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                var text = scalar.GetValue<string>();
                return JsonValue.Create(secret && text.Length > 0 ? Marker : ScrubText(text, options));
            default:
                return node?.DeepClone();
        }
    }

    private static bool IsSecretName(string name)
    {
        var normalized = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return SecretName().IsMatch(normalized);
    }

    internal static string ScrubText(string text, ChatRecordingOptions options)
    {
        foreach (var known in options.KnownSecrets)
        {
            if (!string.IsNullOrEmpty(known))
            {
                text = text.Replace(known, Marker, StringComparison.Ordinal);
            }
        }

        // Base64 binary content: the patterns below could only corrupt it.
        if (IsBase64Data(text))
        {
            return text;
        }

        if (TryParseContainer(text) is { } embedded)
        {
            var scrubbed = Scrub(embedded, options, secret: false)!;
            return JsonNode.DeepEquals(embedded, scrubbed) ? text : scrubbed.ToJsonString();
        }

        text = PrivateKey().Replace(text, Marker);
        text = Authorization().Replace(text, "$1" + Marker);
        text = Bearer().Replace(text, "Bearer " + Marker);
        text = Cookie().Replace(text, "$1: " + Marker);
        text = SecretPair().Replace(text, "$1" + Marker);
        text = QuerySecret().Replace(text, "$1" + Marker);
        text = UrlCredentials().Replace(text, "$1" + Marker + "@");
        text = KnownKeys().Replace(text, Marker);
        text = CardCandidate().Replace(text, match => PassesLuhn(match.Value) ? Marker : match.Value);
        return options.Redact?.Invoke(text) ?? text;
    }

    private static JsonNode? TryParseContainer(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(text);
            // Materialize now: a repeated property name only fails on first access.
            _ = JsonNode.DeepEquals(node, node?.DeepClone());
            return node;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool PassesLuhn(string candidate)
    {
        var digits = candidate.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length is < 13 or > 19 || digits.Distinct().Count() == 1)
        {
            return false;
        }

        var sum = 0;
        for (var index = 0; index < digits.Length; index++)
        {
            var digit = digits[digits.Length - 1 - index] * (index % 2 == 1 ? 2 : 1);
            sum += digit > 9 ? digit - 9 : digit;
        }

        return sum % 10 == 0;
    }

    [GeneratedRegex("(password|passwd|pwd|secret|apikey|accesskey|accountkey|privatekey|connectionstring|token|authorization|cookie|protecteddata)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"(authorization\s*[:=]\s*)(?:(?:bearer|basic|digest|token)\s+)?[^\s,;""'\[]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Authorization();

    [GeneratedRegex(@"\bbearer\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b(set-cookie|cookie)\s*[:=]\s*[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cookie();

    [GeneratedRegex(@"\b((?:[A-Za-z0-9_.\-]*(?:password|passwd|pwd|secret|api[_\-]?key|access[_\-]?key|account[_\-]?key|private[_\-]?key|connection[_\-]?string)|(?:access|refresh|id|auth|bearer|session)[_\-]?token|token)\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;&""'\[]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPair();

    [GeneratedRegex(@"([?&](?:token|key|sig|signature|code|auth|[A-Za-z0-9_.\-]*[_.\-](?:token|signature|secret|password))=)[^&\s""'\[]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecret();

    [GeneratedRegex(@"\b([a-z][a-z0-9+.\-]*://)[^/\s:@""']*:[^/\s@""']+@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9_\-]{16,}|\b[sr]k_(?:live|test)_[A-Za-z0-9]{16,}|\bsb_secret_[A-Za-z0-9_\-]{8,}|\b(?:AKIA|ASIA)[0-9A-Z]{16}|\bAIza[0-9A-Za-z\-_]{35}|\bgh[pousr]_[A-Za-z0-9]{36,}|\bgithub_pat_[A-Za-z0-9_]{22,}|\bxox[baprs]-[A-Za-z0-9\-]{10,}|\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", RegexOptions.CultureInvariant)]
    private static partial Regex KnownKeys();

    [GeneratedRegex(@"(?<![\w.])(?:\d[ -]?){12,18}\d(?![\w.])", RegexOptions.CultureInvariant)]
    private static partial Regex CardCandidate();
}
