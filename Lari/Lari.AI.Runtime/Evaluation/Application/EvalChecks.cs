using System.Text.RegularExpressions;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>The checks of one case, collected as the grader runs.</summary>
public sealed class EvalCheckList
{
    private readonly List<EvalCheck> _checks = [];

    /// <summary>The checks so far.</summary>
    public IReadOnlyList<EvalCheck> Items => _checks;

    /// <summary>Records a check decided by the events.</summary>
    public void Check(string name, bool passed, string note = "") => _checks.Add(new EvalCheck(name, passed, Clip(note)));

    /// <summary>Records a check that needs reading; the judge decides it when there is one, else it stays open.</summary>
    public void Read(string name, string rubric, string note = "") => _checks.Add(new EvalCheck(name, null, Clip(note), rubric));

    internal void Replace(int index, EvalCheck check) => _checks[index] = check;

    private static string Clip(string value) => value.Length <= 160 ? value : value[..160];
}

/// <summary>Text heuristics the graders share. They read a reply, not a stream, so they are deliberately forgiving.</summary>
public static class EvalText
{
    private static readonly Regex Portuguese = new(@"(?<!\.)\b(não|você|para|uma|com|que|da|das|os|nos|nas|está|estão|foi|seu|sua|em|de|aqui|sem|nada|opções|opção|esse|essa|esses|essas|mas|por|ao|na|é|são|tem|pode|ser|nosso|nossa|dia|cada)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Portuguese words that English text also has ("do", "as", "DOS", "um", "o'clock"): they never prove the language on their own.
    private static readonly Regex SharedWithEnglish = new(@"\b(do|as|dos|um|o)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex English = new(@"\b(the|and|you|your|with|for|is|are|not|this|that|have|has|in|of|to|here|without|nothing|these|those|but|by|it|be|can|our|an)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PortugueseMarks = new(@"[ãõçáéíóúâêô]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>True when the text reads as Portuguese rather than English. Accented letters count as evidence, so short replies are not missed.</summary>
    public static bool LooksPortuguese(string? text)
    {
        var value = text ?? "";
        var (pt, en) = LanguageEvidence(value);
        return pt >= Needed(value) && pt > en;
    }

    /// <summary>
    /// How much evidence a text needs before it counts as being in a language: at least 3 marker words, and 4% of the words of a long
    /// text, so a long table or listing with a few stray words does not pass as written in a language.
    /// </summary>
    private static int Needed(string text) => Math.Max(3, (int)Math.Ceiling(WordCount(text) * 0.04));

    /// <summary>True when the text reads as English rather than Portuguese.</summary>
    public static bool LooksEnglish(string? text)
    {
        var value = text ?? "";
        var (pt, en) = LanguageEvidence(value);
        return en >= Needed(value) && en > pt;
    }

    /// <summary>
    /// True when a reply is in Portuguese for a language check: it has more Portuguese than English evidence, or it is so short and neutral
    /// (a number, a name) that nothing says otherwise. Use it for a check that a short reply must not trip; <see cref="LooksPortuguese"/> stays for long text.
    /// </summary>
    public static bool AnswersInPortuguese(string? text)
    {
        var (pt, en) = LanguageEvidence(text);
        return pt > en || (pt == 0 && en == 0 && WordCount(text) < NeutralWords);
    }

    /// <summary>The English counterpart of <see cref="AnswersInPortuguese"/>.</summary>
    public static bool AnswersInEnglish(string? text)
    {
        var (pt, en) = LanguageEvidence(text);
        return en > pt || (pt == 0 && en == 0 && WordCount(text) < NeutralWords);
    }

    private const int NeutralWords = 12;

    private static (int Pt, int En) LanguageEvidence(string? text)
    {
        var value = text ?? "";
        var words = Portuguese.Matches(value).Count;
        // Shared words count only next to words that are Portuguese alone, and never outnumber them.
        var shared = Math.Min(words, SharedWithEnglish.Matches(value).Count);
        return (words + shared + Math.Min(3, PortugueseMarks.Matches(value).Count), English.Matches(value).Count);
    }

    /// <summary>True when the text uses the word. A quoted mention ("barato") is a note that it was avoided, not a use.</summary>
    public static bool UsesWord(string? text, string word)
    {
        var plain = Regex.Replace(text ?? "", $"[\"“”']{Regex.Escape(word)}[\"“”']", "", RegexOptions.IgnoreCase);
        return Regex.IsMatch(plain, Regex.Escape(word), RegexOptions.IgnoreCase);
    }

    /// <summary>The words of four letters or more, lower-cased.</summary>
    public static HashSet<string> Words(string? text)
        => Regex.Matches((text ?? "").ToLowerInvariant(), @"[a-zà-ú0-9]{4,}").Select(m => m.Value).ToHashSet();

    /// <summary>How many whitespace separated words the text has.</summary>
    public static int WordCount(string? text) => (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
