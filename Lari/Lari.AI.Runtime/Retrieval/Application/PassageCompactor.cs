using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>Joins the neighbouring chunks of one document in a result list, so their overlapping text is read once.</summary>
internal static class PassageCompactor
{
    /// <summary>The shortest repeated text taken for chunk overlap; a shorter match is a coincidence.</summary>
    private const int MinimumOverlap = 20;

    /// <summary>The longest merged passage: a run of neighbours is closed before it, so one passage still fits a tool result.</summary>
    private const int MaximumPassageCharacters = 6000;

    /// <summary>
    /// The results with every run of consecutive chunks of a document replaced by one passage, at the position and with the score of
    /// the best of them. The other metadata is that of the first chunk, with the end of the pages and characters of the last one.
    /// </summary>
    public static IReadOnlyList<RagQueryResult> Compact(IReadOnlyList<RagQueryResult> results)
    {
        if (results.Count < 2)
        {
            return results;
        }

        var placed = results
            .Select((result, position) => (Result: result, Position: position, Document: DocumentOf(result), Index: IndexOf(result)))
            .ToList();
        var merged = new List<(int Position, RagQueryResult Result)>(results.Count);
        merged.AddRange(placed.Where(item => item.Document is null || item.Index is null).Select(item => (item.Position, item.Result)));

        foreach (var group in placed.Where(item => item.Document is not null && item.Index is not null).GroupBy(item => item.Document!))
        {
            var ordered = group.OrderBy(item => item.Index).ToList();
            var first = ordered[0];
            var last = first;
            var best = first;
            var text = first.Result.Content;
            foreach (var item in ordered.Skip(1))
            {
                if (item.Index == last.Index + 1 && text.Length + item.Result.Content.Length <= MaximumPassageCharacters)
                {
                    text = Join(text, item.Result.Content);
                    last = item;
                    best = item.Position < best.Position ? item : best;
                    continue;
                }

                merged.Add((best.Position, Passage(first.Result, last.Result, best.Result, text)));
                first = last = best = item;
                text = item.Result.Content;
            }

            merged.Add((best.Position, Passage(first.Result, last.Result, best.Result, text)));
        }

        return merged.OrderBy(item => item.Position).Select(item => item.Result).ToList();
    }

    /// <summary>The results with <c>keywordScore</c> set on those the keyword source also found.</summary>
    public static IReadOnlyList<RagQueryResult> WithKeywordScores(
        IReadOnlyList<RagQueryResult> results,
        IReadOnlyList<RankedResult> keywordHits,
        Func<IDictionary<string, object>, string?> chunkId)
    {
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var hit in keywordHits)
        {
            scores.TryAdd(hit.Id, hit.Score);
        }

        return results
            .Select(result => chunkId(result.Metadata) is { } id && scores.TryGetValue(id, out var score)
                ? result with { Metadata = new Dictionary<string, object>(result.Metadata) { ["keywordScore"] = score } }
                : result)
            .ToList();
    }

    internal static string Join(string first, string second)
    {
        for (var length = Math.Min(first.Length, second.Length); length >= MinimumOverlap; length--)
        {
            if (first.AsSpan(first.Length - length).SequenceEqual(second.AsSpan(0, length)))
            {
                return string.Concat(first, second.AsSpan(length));
            }
        }

        return first + "\n" + second;
    }

    private static RagQueryResult Passage(RagQueryResult first, RagQueryResult last, RagQueryResult best, string text)
    {
        if (ReferenceEquals(first, last))
        {
            return first;
        }

        var metadata = new Dictionary<string, object>(first.Metadata);
        foreach (var key in new[] { RagMetadataKeys.PageEnd, RagMetadataKeys.CharEnd })
        {
            if (last.Metadata.TryGetValue(key, out var value))
            {
                metadata[key] = value;
            }
        }

        return new RagQueryResult(text, best.Score, metadata);
    }

    private static string? DocumentOf(RagQueryResult result)
        => result.Metadata.TryGetValue(RagMetadataKeys.DocumentId, out var value) ? value?.ToString() : null;

    private static int? IndexOf(RagQueryResult result)
        => result.Metadata.TryGetValue(RagMetadataKeys.ChunkIndex, out var value)
            && int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var index)
                ? index
                : null;
}
