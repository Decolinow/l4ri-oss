using System.Text;
using System.Text.RegularExpressions;

namespace Lari.Samples.LgpdScan;

/// <summary>
/// One place in a text where the detector found something that may be personal data.
/// The raw value is not stored here: a candidate is a category, a tier and a character range.
/// </summary>
/// <param name="Category"><c>cpf</c>, <c>cnpj</c>, <c>rg</c>, <c>email</c>, <c>phone</c>, <c>address</c>, <c>health</c> or <c>secret</c>.</param>
/// <param name="Tier"><c>validated</c> (the check digits are correct), <c>format_only</c> (the shape of a CPF or CNPJ but wrong check digits),
/// <c>pattern</c> (a structured shape with no checksum) or <c>contextual</c> (a candidate only the surrounding text can confirm).</param>
/// <param name="Start">First character (inclusive).</param>
/// <param name="End">End of the range (exclusive).</param>
public sealed record PersonalDataCandidate(string Category, string Tier, int Start, int End);

/// <summary>
/// A deterministic, pattern-based detector of personal data. It lives in this sample on purpose: the library has no public
/// detector, and a detector would be a legal-adjacent claim. It finds shapes, not meaning: free-text personal data such as a
/// name is invisible to it, and some of what it flags is not personal data. A model (or a person) judges the context.
/// </summary>
public sealed class PersonalDataDetector
{
    /// <summary>The categories in report order.</summary>
    public static IReadOnlyList<string> Categories { get; } = ["cpf", "cnpj", "rg", "email", "phone", "address", "health", "secret"];

    public const string Validated = "validated";
    public const string FormatOnly = "format_only";
    public const string Pattern = "pattern";
    public const string Contextual = "contextual";

    // Lookarounds are used, so the non-backtracking engine is not an option; every repetition is bounded.
    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private const RegexOptions IgnoreCase = Options | RegexOptions.IgnoreCase;

    private static readonly Regex CpfFormatted = new(@"(?<![\d.])\d{3}\.\d{3}\.\d{3}-\d{2}(?!\d)", Options);
    private static readonly Regex CpfPlain = new(@"(?<!\d)\d{11}(?!\d)", Options);
    private static readonly Regex CnpjFormatted = new(@"(?<![\d.])\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2}(?!\d)", Options);
    private static readonly Regex CnpjPlain = new(@"(?<!\d)\d{14}(?!\d)", Options);
    private static readonly Regex Rg = new(@"\bRG\b[\s:.\-]{0,6}(?<v>\d{1,2}\.?\d{3}\.?\d{3}-?[\dXx])", IgnoreCase);
    private static readonly Regex Email = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", Options);
    private static readonly Regex[] Phones =
    [
        new(@"\+55[\s-]?\(?\d{2}\)?[\s-]?9?\d{4}[\s-]?\d{4}(?!\d)", Options),
        new(@"\(\d{2}\)\s?9?\d{4}-\d{4}(?!\d)", Options),
        new(@"(?<![\d.\-])\d{2}\s9?\d{4}-\d{4}(?!\d)", Options)
    ];

    private static readonly Regex Street = new(
        @"\b(?:Rua|Avenida|Av\.|Travessa|Alameda|Pra[cç]a|Estrada)\s+[\p{L}' ]{2,40}?,?\s*\d{1,5}\b", Options);
    private static readonly Regex Cep = new(@"(?<!\d)\d{5}-\d{3}(?!\d)", Options);

    private static readonly Regex Health = new(
        @"\b(?:hypertension|diabetes|hiv|cancer|depression|asthma|epilepsy|pregnancy)\b|\b(?:ICD|CID)(?:-10)?[\s:]*[A-Z]\d{2}(?:\.\d{1,2})?\b",
        IgnoreCase);

    private static readonly Regex[] Secrets =
    [
        new(@"(?<=authorization\s*[:=]\s*(?:bearer|basic)\s+)[A-Za-z0-9._~+/=\-]{8,}", IgnoreCase),
        new(@"\b(?:password|pwd|passwd|secret|api[_\-]?key|token)\s*=\s*(?<v>[^;\s""']{6,})", IgnoreCase),
        new(@"\b[a-z][a-z0-9]*_(?:key|token|secret)_[A-Za-z0-9]{16,}\b", Options)
    ];

    private readonly HashSet<string> _disabled;

    /// <summary>Creates a detector; <paramref name="disabledCategories"/> switches categories off (a test removes one pattern to prove the evaluator notices).</summary>
    public PersonalDataDetector(IEnumerable<string>? disabledCategories = null)
        => _disabled = new HashSet<string>(disabledCategories ?? [], StringComparer.Ordinal);

    /// <summary>The replacement a masked text carries for a category, for example <c>[CPF]</c>.</summary>
    public static string Placeholder(string category) => $"[{category.ToUpperInvariant()}]";

    /// <summary>Every candidate of <paramref name="text"/> in document order. Overlapping candidates keep the earlier, more specific one.</summary>
    public IReadOnlyList<PersonalDataCandidate> Detect(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new List<(PersonalDataCandidate Candidate, int Priority)>();

        foreach (Match match in CpfFormatted.Matches(text))
        {
            Add(found, "cpf", IsValidCpf(Digits(match.Value)) ? Validated : FormatOnly, match.Index, match.Length, 0);
        }

        foreach (Match match in CpfPlain.Matches(text))
        {
            // Eleven digits are common (order numbers, ids): an unformatted number counts only when its check digits are right.
            if (IsValidCpf(match.Value))
            {
                Add(found, "cpf", Validated, match.Index, match.Length, 1);
            }
        }

        foreach (Match match in CnpjFormatted.Matches(text))
        {
            Add(found, "cnpj", IsValidCnpj(Digits(match.Value)) ? Validated : FormatOnly, match.Index, match.Length, 0);
        }

        foreach (Match match in CnpjPlain.Matches(text))
        {
            if (IsValidCnpj(match.Value))
            {
                Add(found, "cnpj", Validated, match.Index, match.Length, 1);
            }
        }

        foreach (Match match in Rg.Matches(text))
        {
            Add(found, "rg", Pattern, match.Groups["v"].Index, match.Groups["v"].Length, 2);
        }

        foreach (var phone in Phones)
        {
            foreach (Match match in phone.Matches(text))
            {
                Add(found, "phone", Pattern, match.Index, match.Length, 3);
            }
        }

        foreach (Match match in Email.Matches(text))
        {
            Add(found, "email", Pattern, match.Index, match.Length, 4);
        }

        foreach (var secret in Secrets)
        {
            foreach (Match match in secret.Matches(text))
            {
                var group = match.Groups["v"].Success ? match.Groups["v"] : match.Groups[0];
                Add(found, "secret", Pattern, group.Index, group.Length, 5);
            }
        }

        foreach (Match match in Street.Matches(text))
        {
            Add(found, "address", Contextual, match.Index, match.Length, 6);
        }

        foreach (Match match in Cep.Matches(text))
        {
            Add(found, "address", Contextual, match.Index, match.Length, 7);
        }

        foreach (Match match in Health.Matches(text))
        {
            Add(found, "health", Contextual, match.Index, match.Length, 8);
        }

        var accepted = new List<PersonalDataCandidate>();
        foreach (var (candidate, _) in found.OrderBy(item => item.Candidate.Start).ThenBy(item => item.Priority))
        {
            if (accepted.All(other => candidate.Start >= other.End || candidate.End <= other.Start))
            {
                accepted.Add(candidate);
            }
        }

        return accepted;
    }

    /// <summary>Replaces every candidate range with its typed placeholder.</summary>
    public static string Mask(string text, IReadOnlyList<PersonalDataCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(candidates);
        var builder = new StringBuilder();
        var position = 0;
        foreach (var candidate in candidates.OrderBy(item => item.Start))
        {
            builder.Append(text, position, candidate.Start - position).Append(Placeholder(candidate.Category));
            position = candidate.End;
        }

        return builder.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>
    /// About <paramref name="radius"/> characters of context on each side of a candidate, whitespace collapsed, with every
    /// candidate inside the window replaced by its placeholder. No character of any candidate value is in the result.
    /// </summary>
    public static string Excerpt(string text, PersonalDataCandidate candidate, IReadOnlyList<PersonalDataCandidate> all, int radius = 30)
    {
        var start = Math.Max(0, candidate.Start - radius);
        var end = Math.Min(text.Length, candidate.End + radius);
        // Widen the window so that no candidate is cut in the middle.
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var other in all)
            {
                if (other.Start < end && other.End > start)
                {
                    if (other.Start < start) { start = other.Start; changed = true; }
                    if (other.End > end) { end = other.End; changed = true; }
                }
            }
        }

        var inside = all.Where(other => other.Start >= start && other.End <= end).ToList();
        var masked = Mask(text[start..end], inside.Select(other => other with { Start = other.Start - start, End = other.End - start }).ToList());
        return Regex.Replace(masked, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    /// <summary>The characters of <paramref name="value"/> that identify it, so two spellings of one value agree: digits for numbers, lower case for the rest.</summary>
    public static string Normalize(string category, string value)
        => category is "cpf" or "cnpj" or "rg" or "phone" ? Digits(value) : value.Trim().ToLowerInvariant();

    /// <summary>True when the 11 digits are a CPF with correct check digits and not one repeated digit.</summary>
    public static bool IsValidCpf(string digits)
    {
        if (digits.Length != 11 || !digits.All(char.IsAsciiDigit) || digits.Distinct().Count() == 1)
        {
            return false;
        }

        return CheckDigit(digits[..9], 10) == digits[9] - '0' && CheckDigit(digits[..10], 11) == digits[10] - '0';

        static int CheckDigit(string head, int firstWeight)
        {
            var sum = 0;
            for (var i = 0; i < head.Length; i++)
            {
                sum += (head[i] - '0') * (firstWeight - i);
            }

            var rest = sum * 10 % 11;
            return rest == 10 ? 0 : rest;
        }
    }

    /// <summary>True when the 14 digits are a CNPJ with correct check digits and not one repeated digit.</summary>
    public static bool IsValidCnpj(string digits)
    {
        if (digits.Length != 14 || !digits.All(char.IsAsciiDigit) || digits.Distinct().Count() == 1)
        {
            return false;
        }

        return CheckDigit(digits[..12], [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[12] - '0'
            && CheckDigit(digits[..13], [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2]) == digits[13] - '0';

        static int CheckDigit(string head, int[] weights)
        {
            var sum = 0;
            for (var i = 0; i < head.Length; i++)
            {
                sum += (head[i] - '0') * weights[i];
            }

            var rest = sum % 11;
            return rest < 2 ? 0 : 11 - rest;
        }
    }

    private static string Digits(string value) => new(value.Where(char.IsAsciiDigit).ToArray());

    private void Add(List<(PersonalDataCandidate, int)> found, string category, string tier, int start, int length, int priority)
    {
        if (!_disabled.Contains(category))
        {
            found.Add((new PersonalDataCandidate(category, tier, start, start + length), priority));
        }
    }
}
