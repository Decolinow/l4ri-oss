using System.Text.RegularExpressions;

namespace Lari.Samples.DocumentQa;

/// <summary>A passage a retrieval tool returned in a turn: the title and where in the document it is.</summary>
/// <param name="Title">The document title.</param>
/// <param name="Pages">The page label (<c>3</c> or <c>3-4</c>), or null when the chunk has no page.</param>
/// <param name="Chunk">The chunk index, when known.</param>
/// <param name="Section">The section path of the chunk (<c>Leave &gt; Annual leave</c>), or null when it has none.</param>
public sealed record ReturnedPassage(string Title, string? Pages, int? Chunk, string? Section = null);

/// <summary>The result of checking one answer.</summary>
/// <param name="Citations">Every citation found in the answer, as written.</param>
/// <param name="Invalid">Citations that point to no passage a tool returned in the turn.</param>
/// <param name="UncitedSentences">Claim sentences with no citation.</param>
public sealed record CitationCheck(IReadOnlyList<string> Citations, IReadOnlyList<string> Invalid, IReadOnlyList<string> UncitedSentences)
{
    /// <summary>True when there is at least one citation, none is invalid and no claim sentence is uncited.</summary>
    public bool Passed => Citations.Count > 0 && Invalid.Count == 0 && UncitedSentences.Count == 0;

    /// <summary>True for an answer that cites nothing because it says it found nothing (and makes no other claim).</summary>
    public bool IsRefusal { get; init; }
}

/// <summary>
/// Checks the citations of an answer. A citation is <c>[title, page N]</c> (when the chunk has a page) or <c>[title, chunk N]</c> (when it
/// has not), with <c>section S</c> between the title and the location when the chunk has a section path
/// (<c>[title, section S, chunk N]</c>), built from the fields a passage carries. It is valid only when a tool returned a passage with that
/// title and that location (and that section, when the citation names one) in the same turn; a citation of a document no tool returned,
/// or of a page it does not hold, is invalid. A sentence that makes a claim
/// without any citation is flagged. The checker looks at the form and at the source, not at whether the sentence is true.
/// </summary>
public static class CitationChecker
{
    /// <summary>The sentence of a refusal, which needs no citation.</summary>
    public const string RefusalMarker = "could not find";

    private static readonly Regex Citation = new(
        @"\[(?<title>[^\[\],]+?)(?:, section (?<section>[^\[\]]+?))?, (?:page (?<page>\d+(?:-\d+)?)|chunk (?<chunk>\d+))\]",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The citation text for a passage: <c>[title, page 2]</c> or <c>[title, chunk 4]</c>, with <c>section S</c> before the location when
    /// the passage has a section path (<c>[title, section Leave &gt; Annual leave, chunk 4]</c>).
    /// </summary>
    public static string Format(ReturnedPassage passage)
    {
        var section = string.IsNullOrWhiteSpace(passage.Section) ? string.Empty : $", section {passage.Section}";
        return passage.Pages is not null
            ? $"[{passage.Title}{section}, page {passage.Pages}]"
            : $"[{passage.Title}{section}, chunk {passage.Chunk?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}]";
    }

    /// <summary>Checks <paramref name="answer"/> against the passages the tools returned.</summary>
    public static CitationCheck Check(string answer, IReadOnlyList<ReturnedPassage> returned)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(returned);
        var citations = new List<string>();
        var invalid = new List<string>();
        foreach (Match match in Citation.Matches(answer))
        {
            citations.Add(match.Value);
            if (!returned.Any(passage => Points(match, passage)))
            {
                invalid.Add(match.Value);
            }
        }

        var uncited = new List<string>();
        var refusal = answer.Contains(RefusalMarker, StringComparison.OrdinalIgnoreCase);
        foreach (var sentence in Regex.Split(answer, @"(?<=[.!?])\s+"))
        {
            var trimmed = sentence.Trim();
            if (trimmed.Length == 0 || trimmed.Contains(RefusalMarker, StringComparison.OrdinalIgnoreCase) || Citation.IsMatch(trimmed))
            {
                continue;
            }

            // A sentence that only carries the lead-in of the answer is not a claim.
            if (trimmed.StartsWith("I can ", StringComparison.Ordinal) || trimmed.StartsWith("Here is", StringComparison.Ordinal))
            {
                continue;
            }

            uncited.Add(trimmed);
        }

        return new CitationCheck(citations, invalid, uncited) { IsRefusal = refusal && citations.Count == 0 && uncited.Count == 0 };
    }

    private static bool Points(Match citation, ReturnedPassage passage)
    {
        if (!string.Equals(citation.Groups["title"].Value, passage.Title, StringComparison.Ordinal))
        {
            return false;
        }

        if (citation.Groups["section"].Success
            && !string.Equals(citation.Groups["section"].Value, passage.Section, StringComparison.Ordinal))
        {
            return false;
        }

        if (citation.Groups["chunk"].Success)
        {
            return passage.Pages is null
                && passage.Chunk is { } chunk
                && chunk.ToString(System.Globalization.CultureInfo.InvariantCulture) == citation.Groups["chunk"].Value;
        }

        return passage.Pages is { } pages && PageWithin(citation.Groups["page"].Value, pages);
    }

    // A chunk that spans two pages is labelled "2-3": a citation of "2", "3" or "2-3" points to it.
    private static bool PageWithin(string cited, string label)
    {
        if (cited == label)
        {
            return true;
        }

        var range = label.Split('-');
        if (range.Length == 2
            && int.TryParse(range[0], out var first) && int.TryParse(range[1], out var last)
            && int.TryParse(cited, out var page))
        {
            return page >= first && page <= last;
        }

        return false;
    }
}
