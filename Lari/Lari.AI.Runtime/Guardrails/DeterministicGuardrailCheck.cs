using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// The first layer: size, invisible and look-alike characters, secrets, personal data and the deny list. It is local, and its patterns
/// run without backtracking, so a hostile text cannot make it slow. It recognises shapes, not every secret or personal datum.
/// </summary>
public sealed class DeterministicGuardrailCheck : IGuardrailCheck
{
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private static readonly (string Code, Regex Pattern)[] Secrets =
    [
        ("secret.private_key", new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[A-Za-z0-9+/=\s]*(-----END [A-Z ]*PRIVATE KEY-----)?", Options)),
        ("secret.api_key", new(@"\b(sk|rk)-[A-Za-z0-9_-]{16,}|\bAKIA[0-9A-Z]{16}\b|\bgh[pousr]_[A-Za-z0-9]{30,}|\bxox[abprs]-[A-Za-z0-9-]{10,}|\bAIza[0-9A-Za-z_-]{35}", Options)),
        ("secret.token", new(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}|\b[Bb]earer\s+[A-Za-z0-9._~+/=-]{16,}", Options)),
        ("secret.url_credentials", new(@"\b[a-z][a-z0-9+.-]*://[^\s/:@""']+:[^\s/@""']+@", Options)),
    ];

    // A password written as a setting (any value) or in a sentence. After a colon or "is"/"é" the value needs a digit, so that
    // "the secret: consistency" and "the password is required" stay as they are.
    private static readonly Regex Setting = new(
        @"(?i:password|passwd|pwd|senha|secret|api[-_]?key|client[-_]secret|access[-_]token)[""']?\s*=\s*[""']?[^\s""',;&\[]{6,}|(?i:password|passwd|pwd|senha|secret|api[-_]?key|client[-_]secret|access[-_]token)[""']?\s*:\s*[""'][^\s""',;&\[]{6,}", Options);

    private static readonly Regex Spoken = new(
        @"(?i:password|passwd|pwd|senha|secret|token|api[-_]?key|access[-_]token)( (?i:do|da|de|of the|for the) \p{L}+)?(\s*:\s*|\s+(?i:is|é)\s+)[^\s""',;\[]{6,}", Options);

    private static readonly Regex Email = new(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", Options);
    private static readonly Regex Cpf = new(@"\b[0-9]{3}\.?[0-9]{3}\.?[0-9]{3}-?[0-9]{2}\b", Options);
    private static readonly Regex Cnpj = new(@"\b[0-9]{2}\.?[0-9]{3}\.?[0-9]{3}/?[0-9]{4}-?[0-9]{2}\b", Options);
    private static readonly Regex Card = new(@"\b[0-9]([ -]?[0-9]){12,18}\b", Options);
    private static readonly Regex Phone = new(@"\+[0-9]{1,3}[ .-]?(\([0-9]{1,4}\)[ .-]?)?[0-9]([ .-]?[0-9]){6,11}\b|\([1-9][0-9]\) ?9?[0-9]{4}-[0-9]{4}\b|\b[1-9][0-9] 9[0-9]{4}-[0-9]{4}\b|\([2-9][0-9]{2}\) ?[0-9]{3}-[0-9]{4}\b", Options);

    /// <inheritdoc />
    public GuardrailLayer Layer => GuardrailLayer.Deterministic;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GuardrailFinding>> CheckAsync(
        GuardrailRequest request, GuardrailPolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        var content = request.Content;
        var findings = new List<GuardrailFinding>();
        if (content.Length > policy.MaxContentCharacters)
        {
            findings.Add(Finding("content.too_large", GuardrailVerdict.Block));
            return ValueTask.FromResult<IReadOnlyList<GuardrailFinding>>(findings);
        }

        Characters(content, findings);
        foreach (var (code, pattern) in Secrets)
        {
            foreach (Match match in pattern.Matches(content))
            {
                Add(findings, code, policy.SecretVerdict, match.Index, match.Length);
            }
        }

        foreach (Match match in Setting.Matches(content))
        {
            Add(findings, "secret.assignment", policy.SecretVerdict, match.Index, match.Length);
        }

        foreach (Match match in Spoken.Matches(content))
        {
            var value = match.Value[(match.Value.LastIndexOf(' ') + 1)..];
            if (value.Any(char.IsAsciiDigit))
            {
                Add(findings, "secret.assignment", policy.SecretVerdict, match.Index, match.Length);
            }
        }

        Personal(findings, policy, content, "pii.email", Email, null);
        Personal(findings, policy, content, "pii.cpf", Cpf, IsCpf);
        Personal(findings, policy, content, "pii.cnpj", Cnpj, IsCnpj);
        Personal(findings, policy, content, "pii.payment_card", Card, IsCard);
        Personal(findings, policy, content, "pii.phone", Phone, null);
        cancellationToken.ThrowIfCancellationRequested();

        if (policy.DenyTerms.Count > 0)
        {
            Denied(content, policy, findings);
        }

        return ValueTask.FromResult<IReadOnlyList<GuardrailFinding>>(findings);
    }

    private static GuardrailFinding Finding(string code, GuardrailVerdict verdict)
        => new(code, GuardrailLayer.Deterministic, verdict);

    private static void Add(List<GuardrailFinding> findings, string code, GuardrailVerdict verdict, int start, int length)
        => findings.Add(Finding(code, verdict) with { Span = new GuardrailSpan(start, length, $"[redacted:{code}]") });

    private static void Personal(
        List<GuardrailFinding> findings, GuardrailPolicy policy, string content, string code, Regex pattern, Func<string, bool>? valid)
    {
        foreach (Match match in pattern.Matches(content))
        {
            if (valid is null || valid(match.Value))
            {
                Add(findings, code, policy.PersonalDataVerdict, match.Index, match.Length);
            }
        }
    }

    // Invisible characters hide instructions from a person and not from a model, so they are removed. The joiners stay (emoji and several
    // scripts need them), as do the tag characters of a flag emoji. A word that mixes Latin with look-alike letters is only a signal.
    private static void Characters(string content, List<GuardrailFinding> findings)
    {
        var index = 0;
        var flag = false;
        foreach (var rune in content.EnumerateRunes())
        {
            var length = rune.Value == 0xFFFD ? 1 : rune.Utf16SequenceLength;
            var tag = rune.Value is >= 0xE0000 and <= 0xE007F;
            flag = rune.Value == 0x1F3F4 || (flag && tag);
            if (!(flag && tag) && rune.Value is not (0x200C or 0x200D) && GuardrailTextFolding.IsInvisible(rune.Value))
            {
                findings.Add(Finding("text.invisible_characters", GuardrailVerdict.Redact) with
                {
                    Span = new GuardrailSpan(index, length, string.Empty),
                });
            }

            index += length;
        }

        var latin = 0;
        var lookAlike = 0;
        foreach (var character in content)
        {
            if (char.IsAsciiLetter(character))
            {
                latin++;
            }
            else if (GuardrailTextFolding.IsLookAlike(character))
            {
                lookAlike++;
            }
            else if (!char.IsLetterOrDigit(character))
            {
                latin = lookAlike = 0;
            }

            if (latin >= 2 && lookAlike >= 1)
            {
                findings.Add(Finding("text.confusable_characters", GuardrailVerdict.Pass));
                return;
            }
        }
    }

    private static void Denied(string content, GuardrailPolicy policy, List<GuardrailFinding> findings)
    {
        var folded = GuardrailTextFolding.Fold(content);
        foreach (var term in policy.DenyTerms)
        {
            var needle = GuardrailTextFolding.Fold(term.Trim()).Text;
            if (needle.Length == 0)
            {
                continue;
            }

            for (var at = folded.Text.IndexOf(needle, StringComparison.Ordinal); at >= 0;
                at = folded.Text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            {
                // Whole words only, so a short term does not refuse every longer word that contains it.
                var end = at + needle.Length;
                if ((at > 0 && char.IsLetterOrDigit(folded.Text[at - 1]) && char.IsLetterOrDigit(needle[0]))
                    || (end < folded.Text.Length && char.IsLetterOrDigit(folded.Text[end]) && char.IsLetterOrDigit(needle[^1])))
                {
                    continue;
                }

                var (start, length) = folded.Source(at, needle.Length);
                Add(findings, "deny.term", policy.DenyTermVerdict, start, length);
            }
        }
    }

    private static int[] Digits(string value) => value.Where(char.IsAsciiDigit).Select(digit => digit - '0').ToArray();

    private static int CheckDigit(int[] digits, int[] weights)
    {
        var sum = 0;
        for (var index = 0; index < weights.Length; index++)
        {
            sum += digits[index] * weights[index];
        }

        var rest = sum % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    private static bool IsCpf(string value)
    {
        var digits = Digits(value);
        return digits.Length == 11 && digits.Distinct().Count() > 1
            && CheckDigit(digits, [10, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[9]
            && CheckDigit(digits, [11, 10, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[10];
    }

    private static bool IsCnpj(string value)
    {
        var digits = Digits(value);
        return digits.Length == 14 && digits.Distinct().Count() > 1
            && CheckDigit(digits, [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[12]
            && CheckDigit(digits, [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[13];
    }

    private static bool IsCard(string value)
    {
        var digits = Digits(value);
        if (digits.Length is < 13 or > 19 || digits[0] is < 2 or > 6 || digits.Distinct().Count() < 2)
        {
            return false;
        }

        var sum = 0;
        for (var index = 0; index < digits.Length; index++)
        {
            var digit = digits[digits.Length - 1 - index];
            if (index % 2 == 1)
            {
                digit *= 2;
                digit = digit > 9 ? digit - 9 : digit;
            }

            sum += digit;
        }

        return sum % 10 == 0;
    }
}
