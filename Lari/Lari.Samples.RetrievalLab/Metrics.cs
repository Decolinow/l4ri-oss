namespace Lari.Samples.RetrievalLab;

/// <summary>
/// Ranking metrics over a list of chunk keys (<c>title#chunkIndex</c>) and graded relevance (the grade of a relevant key, higher is better).
/// A key that is not in the relevance map has grade 0. A query with nothing relevant (one the corpus cannot answer) scores the same in
/// every metric: 1 when the ranking is empty, which is the right answer, and 0 when it returns anything.
/// </summary>
public static class RetrievalMetrics
{
    /// <summary>Share of the relevant keys found in the first <paramref name="k"/> results (when nothing is relevant: 1 for an empty ranking, 0 otherwise).</summary>
    public static double RecallAtK(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> relevant, int k)
    {
        var total = relevant.Count(pair => pair.Value > 0);
        if (total == 0)
        {
            return ranked.Count == 0 ? 1 : 0;
        }

        return (double)ranked.Take(k).Distinct(StringComparer.Ordinal).Count(key => relevant.GetValueOrDefault(key) > 0) / total;
    }

    /// <summary>1 / rank of the first relevant key in the first <paramref name="k"/> results, or 0 when there is none (when nothing is relevant: 1 for an empty ranking, 0 otherwise).</summary>
    public static double ReciprocalRank(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> relevant, int k)
    {
        if (!relevant.Any(pair => pair.Value > 0))
        {
            return ranked.Count == 0 ? 1 : 0;
        }

        for (var i = 0; i < Math.Min(k, ranked.Count); i++)
        {
            if (relevant.GetValueOrDefault(ranked[i]) > 0)
            {
                return 1.0 / (i + 1);
            }
        }

        return 0;
    }

    /// <summary>
    /// Normalised discounted cumulative gain over the first <paramref name="k"/> results: the gain of a result is its grade and the discount of
    /// the result at rank r (from 1) is 1 / log2(r + 1); the sum is divided by the best possible sum. When nothing is relevant: 1 for an empty ranking, 0 otherwise.
    /// </summary>
    public static double NdcgAtK(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> relevant, int k)
    {
        var ideal = relevant.Values.Where(grade => grade > 0).OrderByDescending(grade => grade).Take(k).ToList();
        if (ideal.Count == 0)
        {
            return ranked.Count == 0 ? 1 : 0;
        }

        double Dcg(IEnumerable<int> grades) => grades.Select((grade, index) => grade / Math.Log2(index + 2)).Sum();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gains = ranked.Take(k).Select(key => seen.Add(key) ? Math.Max(0, relevant.GetValueOrDefault(key)) : 0);
        return Dcg(gains) / Dcg(ideal);
    }
}
