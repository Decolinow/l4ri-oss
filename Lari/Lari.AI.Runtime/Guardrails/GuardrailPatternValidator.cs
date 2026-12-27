using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Guardrails.Ports;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// Refuses expressions that could stall the evaluation or that match nearly any text. Expressions run without backtracking, so their time
/// grows with the text and not exponentially; repeated searches can still add up, which is why each one is also timed on hostile texts.
/// </summary>
public sealed class GuardrailPatternValidator : IGuardrailPatternValidator
{
    /// <summary>The longest expression accepted.</summary>
    public const int MaxPatternCharacters = 300;

    /// <summary>The largest bound of a counted repetition.</summary>
    public const int MaxRepetition = 1_000;

    /// <summary>The time one expression may take on one text while texts are evaluated.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(20);

    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private const int ProbeCharacters = 100_000;

    // Enough searches to show a cost that grows with the square of the text.
    private const int ProbeMatches = 1_000;

    // Ordinary sentences, already folded: lower case, no accents.
    private static readonly string[] Innocent =
    [
        "bom dia, tudo bem?", "pode me ajudar com uma duvida sobre o pedido 4521?", "qual e o horario de funcionamento?",
        "obrigado pela atencao", "quero remarcar a reuniao para quinta as 15h", "segue em anexo o relatorio de vendas do mes",
        "a entrega atrasou e preciso de uma nova previsao", "como faco para atualizar meu cadastro?", "nao consegui abrir o arquivo",
        "o produto chegou em perfeito estado", "me lembre de comprar leite e pao", "qual a previsao do tempo para amanha?",
        "ligue a luz da sala, por favor", "resuma este documento em tres topicos", "vamos almocar ao meio-dia",
        "good morning, how are you?", "can you help me with my order?", "the meeting was moved to friday at 10am",
        "please find the invoice attached", "what are your opening hours?", "thanks a lot for your help",
        "i would like to change the delivery address", "the report shows sales grew 12% this quarter", "turn off the kitchen lights",
        "summarize the article in three bullet points", "remind me to call the dentist tomorrow", "the file did not open on my phone",
        "we are reviewing the contract and will answer soon", "how do i reset the router?", "see you next week",
    ];

    /// <summary>The expression as it is run. Throws when it cannot be built without backtracking.</summary>
    public static Regex Compile(string pattern) => new(pattern, Options, MatchTimeout);

    /// <inheritdoc />
    public GuardrailPatternValidation Validate(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return Refused("pattern.empty", "Write an expression.");
        }

        if (pattern.Length > MaxPatternCharacters)
        {
            return Refused("pattern.too_long", $"Use at most {MaxPatternCharacters} characters.");
        }

        var errors = Constructs(pattern);
        if (errors.Count > 0)
        {
            return new GuardrailPatternValidation(errors);
        }

        Regex regex;
        Regex probe;
        try
        {
            regex = Compile(pattern);
            probe = new Regex(pattern, Options, ProbeTimeout);
        }
        catch (RegexParseException)
        {
            return Refused("pattern.syntax", "This is not a valid expression.");
        }
        catch (NotSupportedException)
        {
            return Refused("pattern.too_complex", "This expression is too large to run safely: use smaller repetitions.");
        }

        try
        {
            if (regex.IsMatch(string.Empty) || Innocent.Count(regex.IsMatch) * 2 > Innocent.Length)
            {
                return Refused("pattern.matches_everything", "This expression matches almost any text.");
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return Slow();
        }

        foreach (var text in HostileTexts(pattern))
        {
            // Twice: the first run also builds the automaton, and a pause of the process is not the expression's fault.
            if (!RunsInTime(probe, text) && !RunsInTime(probe, text))
            {
                return Slow();
            }
        }

        return new GuardrailPatternValidation([]);

        static GuardrailPatternValidation Slow()
            => Refused("pattern.too_slow", "This expression can stall on a long text: make it more specific.");
    }

    private static GuardrailPatternValidation Refused(string code, string message)
        => new([new GuardrailPatternError(code, message)]);

    private static bool RunsInTime(Regex probe, string text)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var matches = 0;
            foreach (var _ in probe.EnumerateMatches(text))
            {
                if (++matches >= ProbeMatches || Stopwatch.GetElapsedTime(started) > ProbeTimeout)
                {
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }

        return Stopwatch.GetElapsedTime(started) <= ProbeTimeout;
    }

    // Long runs of one character and of the expression's own text, each ending in something that spoils a match.
    private static IEnumerable<string> HostileTexts(string pattern)
    {
        var literals = new string(pattern.Where(char.IsLetterOrDigit).ToArray());
        List<string> units = ["a", "0", " ", "a ", pattern];
        if (literals.Length > 0)
        {
            units.AddRange([literals, literals[..1], literals[^1..]]);
        }

        foreach (var unit in units.Distinct(StringComparer.Ordinal))
        {
            var text = new StringBuilder(ProbeCharacters + unit.Length + 1);
            while (text.Length < ProbeCharacters)
            {
                text.Append(unit);
            }

            text.Length = ProbeCharacters;
            yield return text.Append('!').ToString();
        }
    }

    private static List<GuardrailPatternError> Constructs(string pattern)
    {
        var errors = new List<GuardrailPatternError>();
        var classDepth = 0;
        for (var index = 0; index < pattern.Length; index++)
        {
            var character = pattern[index];
            var rest = pattern.AsSpan(index);
            if (character == '\\')
            {
                if (classDepth == 0 && index + 1 < pattern.Length && pattern[index + 1] is (>= '1' and <= '9') or 'k')
                {
                    Add("pattern.backreference", "References to an earlier group are not allowed.");
                }

                index++;
            }
            else if (character == '[')
            {
                classDepth++;
                // A closing bracket right after the opening one is a member of the class.
                var first = index + 1 < pattern.Length && pattern[index + 1] == '^' ? index + 2 : index + 1;
                index = first < pattern.Length && pattern[first] == ']' ? first : index;
            }
            else if (classDepth > 0)
            {
                classDepth -= character == ']' ? 1 : 0;
            }
            else if (rest.StartsWith("(?"))
            {
                if (rest.StartsWith("(?=") || rest.StartsWith("(?!") || rest.StartsWith("(?<=") || rest.StartsWith("(?<!"))
                {
                    Add("pattern.lookaround", "Looking ahead or behind is not allowed.");
                }
                else if (rest.StartsWith("(?>"))
                {
                    Add("pattern.atomic", "Atomic groups are not allowed.");
                }
                else if (rest.StartsWith("(?("))
                {
                    Add("pattern.conditional", "Conditions are not allowed.");
                }
                else if (!(rest.StartsWith("(?:") || rest.StartsWith("(?<") || rest.StartsWith("(?'")
                    || rest.StartsWith("(?i)") || rest.StartsWith("(?i:")))
                {
                    Add("pattern.options", "The only option allowed inside an expression is (?i).");
                }
            }
            else if (character == '{' && Repetition(rest) > MaxRepetition)
            {
                Add("pattern.repetition", $"Repeat at most {MaxRepetition} times.");
            }
        }

        return errors;

        void Add(string code, string message)
        {
            if (errors.All(error => error.Code != code))
            {
                errors.Add(new GuardrailPatternError(code, message));
            }
        }
    }

    // The largest number of a {n}, {n,} or {n,m} at the start of the span; zero when it is not one.
    private static long Repetition(ReadOnlySpan<char> text)
    {
        var largest = 0L;
        var current = 0L;
        for (var index = 1; index < text.Length; index++)
        {
            if (char.IsAsciiDigit(text[index]))
            {
                current = Math.Min(int.MaxValue, (current * 10) + (text[index] - '0'));
                largest = Math.Max(largest, current);
            }
            else if (text[index] == ',')
            {
                current = 0;
            }
            else
            {
                return text[index] == '}' ? largest : 0;
            }
        }

        return 0;
    }
}
