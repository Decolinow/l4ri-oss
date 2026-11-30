using BenchmarkDotNet.Attributes;

namespace Lari.AI.Benchmarks;

/// <summary>
/// Benchmarks the CPU-only scoring formula used in DefaultRagService.CalculateEnrichedScore
/// (private static — reproduced here since it can't be called directly).
/// The formula: vectorScore×0.75 + importance×(0.15/4) + lexicalMatch×0.10, clamped to [0,1].
/// </summary>
[MemoryDiagnoser]
public class RagScoringBenchmarks
{
    private IReadOnlyList<ScoringCandidate> _candidates10 = null!;
    private IReadOnlyList<ScoringCandidate> _candidates100 = null!;
    private const string Query = "what is the best approach for vector search in .NET";

    [Params(10, 100)]
    public int CandidateCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var rng = new Random(42);
        var candidates = new List<ScoringCandidate>(CandidateCount);
        for (var i = 0; i < CandidateCount; i++)
        {
            candidates.Add(new ScoringCandidate(
                rng.NextDouble(),
                rng.Next(1, 6),
                i == 0 ? "vector search .NET best approach" : $"random content {i} with some words"));
        }

        if (CandidateCount == 10) _candidates10 = candidates;
        else _candidates100 = candidates;
    }

    [Benchmark(Baseline = true)]
    public double[] ScoreAllCandidates()
    {
        var candidates = CandidateCount == 10 ? _candidates10 : _candidates100;
        var results = new double[candidates.Count];
        var queryTerms = Query
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length > 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        for (var i = 0; i < candidates.Count; i++)
        {
            results[i] = CalculateEnrichedScore(candidates[i], queryTerms);
        }

        return results;
    }

    private static double CalculateEnrichedScore(ScoringCandidate candidate, string[] queryTerms)
    {
        var importanceScore = (candidate.Importance - 1) / 4.0 * 0.15;
        var lexicalMatch = string.IsNullOrEmpty(candidate.Content) || queryTerms.Length == 0
            ? 0.0
            : queryTerms.Count(t => candidate.Content.Contains(t, StringComparison.OrdinalIgnoreCase)) / (double)queryTerms.Length;
        var lexicalScore = lexicalMatch * 0.10;
        var raw = candidate.VectorScore * 0.75 + importanceScore + lexicalScore;
        return raw < 0 ? 0 : raw > 1 ? 1 : raw;
    }

    private readonly record struct ScoringCandidate(double VectorScore, int Importance, string Content);
}
