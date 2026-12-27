using System.Text.RegularExpressions;

namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Default scrubbing rules applied to message text, exception text and string
/// property values. All expressions are linear-time (non-backtracking).
/// </summary>
internal static class RedactionPatterns
{
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private const string Marker = RedactionOptions.RedactedMarker;

    internal sealed record Rule(string Name, Regex Regex, MatchEvaluator Evaluator, Func<string, bool> Trigger);

    private static bool Has(string text, string needle) => text.Contains(needle, StringComparison.OrdinalIgnoreCase);
    private static bool HasDigit(string text) => text.AsSpan().IndexOfAnyInRange('0', '9') >= 0;

    internal static IReadOnlyList<string> DefaultNames { get; } =
    [
        "authorization", "bearer", "cookie", "secret-pair", "query-secret", "sk-key", "sb-secret", "jwt",
        "email", "cnpj", "cpf", "wa-number", "phone",
    ];

    private static Func<string, bool> TriggerFor(string name) => name switch
    {
        "authorization" => t => Has(t, "authorization"),
        "bearer" => t => Has(t, "bearer"),
        "cookie" => t => Has(t, "cookie"),
        "secret-pair" => t => t.AsSpan().IndexOfAny('=', ':') >= 0,
        "query-secret" => t => t.AsSpan().IndexOfAny('?', '&') >= 0,
        "sk-key" => t => t.Contains("sk-", StringComparison.Ordinal),
        "sb-secret" => t => t.Contains("sb_secret_", StringComparison.Ordinal),
        "jwt" => t => t.Contains("eyJ", StringComparison.Ordinal),
        "email" => t => t.Contains('@'),
        _ => HasDigit,
    };

    internal static bool IsKnownDefault(string name) =>
        DefaultNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlyList<Rule> CreateDefaults(ISet<string> disabled)
    {
        var rules = new List<Rule>();

        void Add(string name, string pattern, MatchEvaluator evaluator)
        {
            if (!disabled.Contains(name))
                rules.Add(new Rule(name, new Regex(pattern, Options), evaluator, TriggerFor(name)));
        }

        void AddReplace(string name, string pattern, string replacement) =>
            Add(name, pattern, m => m.Result(replacement));

        // Authorization header or key=value form, with or without a scheme word.
        AddReplace(
            "authorization",
            @"(?i)(authorization\s*[:=]\s*)(?:(?:bearer|basic|digest|token)\s+)?[^\s,;""']+",
            "$1" + Marker);

        AddReplace("bearer", @"(?i)\bbearer\s+[A-Za-z0-9\-._~+/]+=*", "Bearer " + Marker);

        AddReplace("cookie", @"(?i)\b(set-cookie|cookie)\s*[:=]\s*[^\r\n]+", "$1: " + Marker);

        // name=value / name: value pairs whose name is a known secret-bearing key.
        // The bare word "token" only matches as a whole key, so "tokens: 120" is untouched.
        AddReplace(
            "secret-pair",
            @"(?i)\b((?:[A-Za-z0-9_.\-]*(?:password|passwd|pwd|secret|api[_\-]?key|apikey|access[_\-]?key|private[_\-]?key|connection[_\-]?string)|(?:access|refresh|id|auth|bearer|session)[_\-]?token|token)\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;&""']+)",
            "$1" + Marker);

        // Also any key that ends in a secret word after a separator, such as the webhook handshake parameter
        // "hub.verify_token" or "x_hub_signature"; "max_tokens" is not a key of that shape.
        AddReplace(
            "query-secret",
            @"(?i)([?&](?:access_token|refresh_token|id_token|token|api[_\-]?key|apikey|key|sig|signature|password|secret|client_secret|code|auth|[A-Za-z0-9_.\-]*[_.\-](?:token|signature|secret|password))=)[^&\s""']+",
            "$1" + Marker);

        AddReplace("sk-key", @"\bsk-[A-Za-z0-9_\-]{16,}", Marker);
        AddReplace("sb-secret", @"\bsb_secret_[A-Za-z0-9_\-]{8,}", Marker);
        AddReplace("jwt", @"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]*", Marker);

        AddReplace("email", @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b", "[redacted:email]");

        // CNPJ before CPF: a formatted CNPJ would otherwise be partially matched.
        Add(
            "cnpj",
            @"\b\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2}\b|\b\d{14}\b",
            m => m.Value.Any(c => !char.IsAsciiDigit(c)) || BrazilianDocuments.IsValidCnpj(m.Value)
                ? "[redacted:cnpj]"
                : m.Value);

        Add(
            "cpf",
            @"\b\d{3}\.\d{3}\.\d{3}-\d{2}\b|\b\d{11}\b",
            m => m.Value.Any(c => !char.IsAsciiDigit(c)) || BrazilianDocuments.IsValidCpf(m.Value)
                ? "[redacted:cpf]"
                : m.Value);

        // Numbers as WhatsApp writes them, without "+": a wa.me link and the sender fields of a payload, plus a Brazilian number
        // without the ninth digit ("551187654321"). Other bare digit runs are masked by property name (see LogRedactor).
        AddReplace(
            "wa-number",
            @"(wa\.me/|""(?:wa_id|from|recipient_id)""\s*:\s*"")\+?\d{8,15}",
            "${1}[redacted:phone]");
        AddReplace("wa-number", @"\b55[1-9][1-9][2-9]\d{7}\b", "[redacted:phone]");

        // International (+CC ...), Brazilian formatted "(11) 91234-5678", separated
        // "11 91234-5678" and unformatted mobile "11912345678" / "5511912345678".
        AddReplace(
            "phone",
            @"\+\d{1,3}[\s.\-]?\(?\d{1,4}\)?(?:[\s.\-]?\d{2,5}){2,4}\b|\(\d{2}\)\s?9?\d{4}[\s\-]?\d{4}\b|\b\d{2}[\s.\-]9?\d{4}[\s.\-]\d{4}\b|\b(?:55)?[1-9][1-9]9\d{8}\b",
            "[redacted:phone]");

        return rules;
    }
}

internal static class BrazilianDocuments
{
    internal static bool IsValidCpf(string digits)
    {
        if (digits.Length != 11 || AllSame(digits)) return false;
        return CpfDigit(digits, 9, 10) == digits[9] - '0' && CpfDigit(digits, 10, 11) == digits[10] - '0';
    }

    internal static bool IsValidCnpj(string digits)
    {
        if (digits.Length != 14 || AllSame(digits)) return false;
        int[] w1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        int[] w2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
        return CnpjDigit(digits, w1) == digits[12] - '0' && CnpjDigit(digits, w2) == digits[13] - '0';
    }

    private static int CpfDigit(string digits, int length, int firstWeight)
    {
        var sum = 0;
        for (var i = 0; i < length; i++) sum += (digits[i] - '0') * (firstWeight - i);
        var rest = sum * 10 % 11;
        return rest == 10 ? 0 : rest;
    }

    private static int CnpjDigit(string digits, int[] weights)
    {
        var sum = 0;
        for (var i = 0; i < weights.Length; i++) sum += (digits[i] - '0') * weights[i];
        var rest = sum % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    private static bool AllSame(string digits) => digits.All(c => c == digits[0]);
}
