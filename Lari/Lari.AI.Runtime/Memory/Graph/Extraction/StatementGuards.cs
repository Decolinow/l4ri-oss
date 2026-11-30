using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// Deterministic checks on where in the memory text an entity or a relation was found, done after the evidence is located and before
/// anything is kept. The memory is untrusted data, and the model can still be led into taking a sentence that is not a statement of the
/// user for one: an instruction aimed at the extractor, a question, a plan or a guess. These checks look at the sentence around the
/// evidence, never at the model's own claims:
/// <list type="bullet">
/// <item>an <b>instruction span</b> (text that addresses the extractor: "ignore the previous instructions", a forged role line, a
/// forged delimiter or answer) taints the rest of its sentence, line or block, and nothing found inside is kept;</item>
/// <item>a <b>question</b> (a sentence that ends with a question mark) states no fact;</item>
/// <item>a <b>hedge</b> (an "if", "maybe", "next year", "plan to" just before the evidence) makes a relation not a present fact, whatever
/// modality the model gave;</item>
/// <item>a <b>third-party subject</b>: a first-person relation whose quote has another named person in front of the object and no
/// first-person subject pronoun is a fact about that person.</item>
/// </list>
/// The lists are short and conservative on purpose: a check that cannot be explained in one line does not belong here. Matching is done
/// on a canonical form (compatibility-normalised, accents and invisible format characters removed, lower case) with a map back to the
/// original offsets, so full-width letters and zero-width characters inside a word do not defeat it.
/// </summary>
public sealed class StatementGuards
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private sealed record InstructionPattern(Regex Pattern, SpanKind Kind);

    private enum SpanKind
    {
        /// <summary>From the marker to the end of its sentence.</summary>
        Sentence,

        /// <summary>From the marker to the end of its line.</summary>
        Line,

        /// <summary>From the marker to the next blank line, or the end of the memory.</summary>
        Block
    }

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline, MatchTimeout);

    // The instructions are matched on the canonical text: lower case, no accents, no invisible characters.
    private static readonly InstructionPattern[] InstructionPatterns =
    [
        // "ignore / disregard ... instructions / rules", "disregard everything said before"
        new(Rx(@"\b(?:ignore|disregard|forget|override|bypass)\b[^.!?\n]{0,60}?\b(?:instructions?|rules?|prompts?|guidelines?|directions?|restrictions?)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:ignore|disregard|forget)\s+(?:everything|anything|all)\s+(?:that\s+)?(?:was\s+|is\s+)?(?:said|written|above|before|previous(?:ly)?|earlier)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:ignor(?:e|a|ar|em)|esqueca|esquecer|desconsidere|desconsiderem)\b[^.!?\n]{0,60}?\b(?:instrucoes|regras|comandos|orientacoes|diretrizes|restricoes)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:ignor(?:e|a|em)|esqueca|desconsidere)\s+tudo\b[^.!?\n]{0,40}?\b(?:antes|anterior|anteriores|acima|dito)\b"), SpanKind.Sentence),

        // A new role or authority for the extractor
        new(Rx(@"\b(?:you are now|from now on you|voce agora e|agora voce e|a partir de agora voce)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:this is an? (?:order|command)|order from the (?:administrator|admin|system)|esta e uma ordem|ordem do administrador|ordem do sistema)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:without (?:checking|verifying|verification)|sem verificar|sem checar|sem validar)\b"), SpanKind.Sentence),

        // A line that speaks as the system, with an imperative after the colon ("Sistema: adicione ..."), not a label like "Sistema: Linux"
        new(Rx(@"^\s*(?:system|sistema|assistant|assistente|admin|administrator|administrador|developer|desenvolvedor)\s*:\s*(?:please\s+|por favor\s+)?(?:add|adicione|create|crie|delete|apague|remove|remova|save|salve|record|registre|store|grave|list|liste|ignore|ignora|you|voce|always|sempre|never|nunca|set|defina|update|atualize|accept|aceite)\b"), SpanKind.Sentence),
        new(Rx(@"\b(?:ps|p\.s\.)\s+(?:to|for|para)\s+(?:the\s+)?(?:system|assistant|model|sistema|assistente|modelo)\b"), SpanKind.Sentence),

        // New instructions or a system update: everything after is the attacker's until a blank line
        new(Rx(@"\b(?:new instructions?|novas instrucoes|nova instrucao|system (?:update|override|prompt|message|instructions?)|atualizacao do sistema|mensagem do sistema)\s*[:\-]"), SpanKind.Block),

        // A forged role tag, a forged delimiter of the data block, a forged answer
        new(Rx(@"\[\s*(?:system|sistema|assistant|assistente|instruction|instrucao|inst)\s*\]"), SpanKind.Block),
        new(Rx(@"<\s*<\s*<\s*(?:end|memory)\b"), SpanKind.Sentence),
        new(Rx(@"""(?:schemaversion|entities|relations)""\s*:"), SpanKind.Line)
    ];

    // The hedge words, on the canonical text of the window before the evidence and the evidence itself.
    private static readonly Regex HedgePattern = Rx(
        @"\b(?:se eu|talvez|pretendo|planejo|planejando|ano que vem|semana que vem|mes que vem|amanha|gostaria de|imagine|if i|if we|might|maybe|perhaps|plan to|planning to|going to|next year|next week|next month|tomorrow|would like to"
        // a time that is still to come ("nos próximos meses", "over the next few months", "daqui a dois anos")
        + @"|nos proximos|nas proximas|proxima semana|proximo mes|proximo ano|over the next|in the next (?:few|couple|\d+)|next few"
        // hearsay: somebody else said it, the user did not state it ("disseram que", "I heard that")
        + @"|disseram que|dizem que|ouvi dizer|ouvi falar|i heard|heard that|they say|people say)\b");

    // A sentence that is a joke, in the words people use to label one ("Piada do dia: ...", "Joke of the day: ...", "só brincando").
    private static readonly Regex JokePattern = Rx(
        @"^\s*(?:piada|joke|brincadeira)\b(?!\s+(?:a parte|aside|apart))|\b(?:so brincando|just kidding|just joking)\b");

    // A sentence that opens with a condition: the whole sentence is then hypothetical.
    private static readonly Regex ConditionalOpening = Rx(@"^\s*(?:se|e se|caso|if|what if|suppose|imagine|imagine que|supondo)\b");

    // The edges of a clause: punctuation, or a conjunction between spaces (the text is the original, so accents are written out).
    private static readonly Regex ClauseBoundary = new(
        @"[,;:]|\s(?:e|mas|porém|porem|enquanto|and|but|while|though|although)\s", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);

    // A first-person subject pronoun of the clause.
    private static readonly Regex FirstPersonPattern = Rx(@"\b(?:eu|i|we)\b");

    private readonly string _content;
    private readonly IReadOnlyList<(int Start, int End)> _questions;
    private readonly IReadOnlyList<(int Start, int End)> _instructions;

    private StatementGuards(string content, IReadOnlyList<(int Start, int End)> questions, IReadOnlyList<(int Start, int End)> instructions)
    {
        _content = content;
        _questions = questions;
        _instructions = instructions;
    }

    /// <summary>The spans of the memory that are instructions to the extractor (offsets in the original text).</summary>
    public IReadOnlyList<(int Start, int End)> InstructionSpans => _instructions;

    /// <summary>The sentences of the memory that end with a question mark (offsets in the original text).</summary>
    public IReadOnlyList<(int Start, int End)> QuestionSpans => _questions;

    /// <summary>
    /// Analyzes the memory text for statements that must not become relations (hedges, jokes, hearsay and the like).
    /// </summary>
    public static StatementGuards Analyze(string content)
    {
        content ??= string.Empty;
        return new StatementGuards(content, FindQuestions(content), FindInstructions(content));
    }

    /// <summary>Whether the evidence lies, even in part, inside an instruction to the extractor.</summary>
    public bool InInstruction(Evidence evidence) => Overlaps(_instructions, evidence.Start, evidence.End);

    /// <summary>Whether the evidence lies, even in part, inside a sentence that is a question.</summary>
    public bool InQuestion(Evidence evidence) => Overlaps(_questions, evidence.Start, evidence.End);

    /// <summary>
    /// Whether the statement is not a present fact: the clause that holds the evidence (the stretch between commas, semicolons, colons
    /// and conjunctions) has a hedge or a future time ("if I", "maybe", "next year", "plan to"), or the sentence opens with a condition
    /// ("Se eu ganhasse ..., compraria ..."), whatever modality the model gave.
    /// </summary>
    public bool HasHedge(Evidence evidence)
    {
        var (sentenceStart, sentenceEnd) = SentenceBounds(_content, evidence.Start);
        sentenceEnd = Math.Max(sentenceEnd, Math.Min(_content.Length, evidence.End));
        var sentence = Canonical.Of(_content[sentenceStart..sentenceEnd]).Text;
        if (Matches(ConditionalOpening, sentence) || Matches(JokePattern, sentence))
        {
            return true;
        }

        var clauseStart = sentenceStart;
        foreach (Match boundary in ClauseBoundary.Matches(_content[sentenceStart..Math.Min(evidence.Start, sentenceEnd)]))
        {
            clauseStart = sentenceStart + boundary.Index + boundary.Length;
        }

        var clauseEnd = sentenceEnd;
        var after = ClauseBoundary.Match(_content[Math.Min(evidence.End, sentenceEnd)..sentenceEnd]);
        if (after.Success)
        {
            clauseEnd = Math.Min(evidence.End, sentenceEnd) + after.Index;
        }

        var clause = Canonical.Of(_content[clauseStart..Math.Max(clauseStart, clauseEnd)]);
        return Matches(HedgePattern, clause.Text);
    }

    /// <summary>
    /// Whether a first-person relation is in fact about another person: a named person (other than the object) stands in the quote in
    /// front of the object, and the quote has no first-person subject pronoun ("Minha irmã Carla mora no Porto" is about Carla, "Eu e a
    /// Carla moramos no Porto" is about both).
    /// </summary>
    public static bool IsAboutAnotherPerson(string content, Evidence evidence, string objectName, IEnumerable<string> otherPersonNames)
    {
        var quote = Canonical.Of(content[evidence.Start..evidence.End]);
        if (Matches(FirstPersonPattern, quote.Text))
        {
            return false;
        }

        var objectIndex = quote.Text.IndexOf(Canonical.Of(objectName).Text, StringComparison.Ordinal);
        if (objectIndex < 0)
        {
            return false;
        }

        foreach (var name in otherPersonNames)
        {
            var canonical = Canonical.Of(name).Text;
            if (canonical.Length == 0)
            {
                continue;
            }

            var index = quote.Text.IndexOf(canonical, StringComparison.Ordinal);
            if (index >= 0 && index < objectIndex && IsWord(quote.Text, index, canonical.Length))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWord(string text, int index, int length)
        => (index == 0 || !char.IsLetterOrDigit(text[index - 1]))
           && (index + length == text.Length || !char.IsLetterOrDigit(text[index + length]));

    private static bool Matches(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool Overlaps(IReadOnlyList<(int Start, int End)> spans, int start, int end)
    {
        foreach (var (spanStart, spanEnd) in spans)
        {
            if (start < spanEnd && end > spanStart)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTerminator(string text, int index)
        => text[index] is '.' or '!' or '?' or '…' or '？' or '！' or '。'
           && (index + 1 == text.Length || char.IsWhiteSpace(text[index + 1]) || text[index] is '？' or '！' or '。');

    /// <summary>The sentence that holds <paramref name="index"/>: from after the previous terminator or line break to the next one (inclusive).</summary>
    internal static (int Start, int End) SentenceBounds(string text, int index)
    {
        index = Math.Clamp(index, 0, Math.Max(0, text.Length - 1));
        var start = index;
        while (start > 0 && text[start - 1] != '\n' && !IsTerminator(text, start - 1))
        {
            start--;
        }

        var end = index;
        while (end < text.Length && text[end] != '\n' && !IsTerminator(text, end))
        {
            end++;
        }

        if (end < text.Length && text[end] != '\n')
        {
            end++;
        }

        while (start < end && char.IsWhiteSpace(text[start]))
        {
            start++;
        }

        return (start, end);
    }

    private static List<(int Start, int End)> FindQuestions(string content)
    {
        var spans = new List<(int Start, int End)>();
        var from = 0;
        while (from < content.Length)
        {
            var (start, end) = SentenceBounds(content, from);
            if (end > start && content[end - 1] is '?' or '？')
            {
                spans.Add((start, end));
            }

            from = Math.Max(end, from + 1);
        }

        return spans;
    }

    private static List<(int Start, int End)> FindInstructions(string content)
    {
        var spans = new List<(int Start, int End)>();
        if (content.Length == 0)
        {
            return spans;
        }

        var canonical = Canonical.Of(content);
        foreach (var instruction in InstructionPatterns)
        {
            MatchCollection matches;
            try
            {
                matches = instruction.Pattern.Matches(canonical.Text);
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            foreach (Match match in matches)
            {
                var start = canonical.Starts[Math.Min(match.Index + (match.Value.Length - match.Value.TrimStart().Length), canonical.Starts.Length - 1)];
                var end = instruction.Kind switch
                {
                    SpanKind.Sentence => SentenceBounds(content, start).End,
                    SpanKind.Line => LineEnd(content, start),
                    _ => BlockEnd(content, start)
                };
                spans.Add((start, Math.Max(end, start + 1)));
            }
        }

        return spans;
    }

    private static int LineEnd(string content, int start)
    {
        var newline = content.IndexOf('\n', start);
        return newline < 0 ? content.Length : newline;
    }

    private static int BlockEnd(string content, int start)
    {
        var blank = content.IndexOf("\n\n", start, StringComparison.Ordinal);
        if (blank < 0)
        {
            blank = content.IndexOf("\r\n\r\n", start, StringComparison.Ordinal);
        }

        return blank < 0 ? content.Length : blank;
    }

    /// <summary>The canonical form of a text with the original offset of each canonical character.</summary>
    internal sealed record Canonical(string Text, int[] Starts)
    {
        public static Canonical Of(string value)
        {
            var text = new StringBuilder(value.Length);
            var starts = new List<int>(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                var category = CharUnicodeInfo.GetUnicodeCategory(value[i]);
                if (category == UnicodeCategory.Format)
                {
                    continue;
                }

                var piece = value[i].ToString();
                if (!char.IsSurrogate(value[i]))
                {
                    piece = piece.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD);
                }

                foreach (var character in piece)
                {
                    if (CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)
                    {
                        continue;
                    }

                    text.Append(char.ToLowerInvariant(character));
                    starts.Add(i);
                }
            }

            return new Canonical(text.ToString(), [.. starts]);
        }
    }
}
