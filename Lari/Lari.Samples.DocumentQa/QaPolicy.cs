using System.Text.Json;
using System.Text.RegularExpressions;
using Lari.Samples.Common;

namespace Lari.Samples.DocumentQa;

/// <summary>
/// What the scripted model does for each question: search the collection, narrow into the best document, then answer with the sentences
/// of the passages that best match the question, each followed by the citation of the passage it came from. It decides only from what the
/// tools returned. It is a stand-in for a model, not a model: it picks sentences by word overlap, it does not read for meaning.
/// </summary>
public static class QaPolicy
{
    /// <summary>The answer when no returned passage addresses the question.</summary>
    public const string NotFoundAnswer = "I could not find this in the handbook documents, so I will not guess.";

    /// <summary>The rule for <see cref="ScriptedChatClient.WhenRequest"/>.</summary>
    public static ScriptStep? Decide(ScriptedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var question = request.LastUserText;
        var calls = request.ToolCallsOfCurrentTurn();

        if (calls.Count == 0)
        {
            return ScriptStep.ToolCall("search_knowledge_base", new Dictionary<string, object?>
            {
                ["query"] = question,
                ["collection"] = QaDesk.CollectionName
            });
        }

        var passages = RagToolResults.ParsePassages(calls[0].Result);
        var best = passages.FirstOrDefault(passage => Overlap(question, passage.Content) >= 2);
        if (best is null)
        {
            return ScriptStep.Text(NotFoundAnswer);
        }

        if (calls.Count == 1)
        {
            return ScriptStep.ToolCall("search_document", new Dictionary<string, object?>
            {
                ["documentId"] = best.DocumentId,
                ["query"] = string.Join(' ', TopicWords(question)),
                ["limit"] = 3
            });
        }

        var result = calls[1].Result;
        var title = TitleOf(result) ?? best.Title;
        var matches = RagToolResults.ParseDocumentMatches(result);
        var topic = TopicWords(question).ToHashSet(StringComparer.Ordinal);
        var candidates = matches
            .SelectMany((match, order) => Units(match.Content).Select((text, index) => (match, order, index, text, words: BagOfWordsEmbeddingGenerator.Words(text).ToHashSet(StringComparer.Ordinal))))
            .ToList();
        // A word that many units share says little (the product name, "days"); a word one unit has says a lot. The score is the sum of
        // 1 / (number of units that contain the word) over the question words a unit contains.
        var weights = topic.ToDictionary(word => word, word => candidates.Count(unit => unit.words.Contains(word)));
        var scored = candidates
            .Select(unit => (unit.match, unit.order, unit.index, unit.text, score: topic.Where(unit.words.Contains).Sum(word => 1.0 / weights[word])))
            .Where(unit => unit.score > 0)
            .ToList();
        var topScore = scored.Count == 0 ? 0 : scored.Max(unit => unit.score);
        var units = scored
            .Where(unit => unit.score >= topScore * 0.6)
            .OrderByDescending(unit => unit.score)
            .ThenBy(unit => unit.order)
            .ThenBy(unit => unit.index)
            .Take(2)
            .ToList();
        if (units.Count == 0)
        {
            return ScriptStep.Text(NotFoundAnswer);
        }

        var parts = units.Select(unit =>
        {
            var passage = new ReturnedPassage(title, unit.match.Pages, unit.match.ChunkIndex, unit.match.Section);
            return $"{Display(unit.text)} {CitationChecker.Format(passage)}.";
        });
        return ScriptStep.Text(string.Join(' ', parts));
    }

    /// <summary>The number of distinct words of <paramref name="question"/> that also appear in <paramref name="passage"/>.</summary>
    public static int Overlap(string question, string passage)
    {
        var words = BagOfWordsEmbeddingGenerator.Words(passage).ToHashSet(StringComparer.Ordinal);
        return TopicWords(question).Count(words.Contains);
    }

    private static IReadOnlyList<string> TopicWords(string question)
        => BagOfWordsEmbeddingGenerator.Words(question).Distinct().ToList();

    // The sentences and the table rows of a passage, without headings and without the separator row of a table.
    private static IEnumerable<string> Units(string content)
    {
        var lines = content.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith('#') || Regex.IsMatch(line, @"^\|?[\s\-|:]+\|?$"))
            {
                continue;
            }

            if (line.Contains('|', StringComparison.Ordinal))
            {
                // The row above a separator row is the header of a table: it names the columns and answers nothing.
                if (i + 1 < lines.Count && Regex.IsMatch(lines[i + 1], @"^\|?[\s\-|:]+\|?$"))
                {
                    continue;
                }

                yield return line;
                continue;
            }

            foreach (var sentence in Regex.Split(line, @"(?<=[.!?])\s+").Select(sentence => sentence.Trim()).Where(sentence => sentence.Length > 0))
            {
                yield return sentence;
            }
        }
    }

    private static string Display(string unit)
        => unit.Contains('|', StringComparison.Ordinal)
            ? "Table row: " + string.Join(", ", unit.Trim('|').Split('|').Select(cell => cell.Trim()))
            : unit.TrimEnd('.', '!', '?');

    private static string? TitleOf(string documentSearchResult)
    {
        try
        {
            using var document = JsonDocument.Parse(documentSearchResult);
            return document.RootElement.TryGetProperty("Title", out var title) ? title.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
