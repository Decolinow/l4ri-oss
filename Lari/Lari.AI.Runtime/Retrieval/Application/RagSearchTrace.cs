using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>Collects what one collection search did (sources, failed or skipped stages, the score floor) while it runs.</summary>
internal sealed class RagSearchTrace
{
    private readonly List<string> _requested = [];
    private readonly List<string> _answered = [];
    private readonly List<string> _degradations = [];

    public int RemovedByScoreFloor { get; private set; }

    public bool ScoreFloorSkipped { get; private set; }

    public void Request(string source)
    {
        if (!_requested.Contains(source))
        {
            _requested.Add(source);
        }
    }

    public void Answered(string source)
    {
        if (!_answered.Contains(source))
        {
            _answered.Add(source);
        }
    }

    /// <summary>Records a stage that failed or was skipped as <c>stage:reason</c>; the counter is recorded once per entry.</summary>
    public void Degrade(string stage, string reason)
    {
        var entry = $"{stage}:{reason}";
        if (!_degradations.Contains(entry))
        {
            _degradations.Add(entry);
            LariDiagnostics.RecordRagQueryDegraded(stage);
        }
    }

    private readonly Dictionary<string, List<RagResultSource>> _rankings = new(StringComparer.Ordinal);

    public bool Reranked { get; private set; }

    public void MarkReranked() => Reranked = true;

    /// <summary>Remembers where a source placed each chunk; the list is in the source's order.</summary>
    public void Ranked(string source, IEnumerable<(string? ChunkId, double Score)> ranked)
    {
        var rank = 0;
        foreach (var (chunkId, score) in ranked)
        {
            rank++;
            if (chunkId is null)
            {
                continue;
            }

            if (!_rankings.TryGetValue(chunkId, out var places))
            {
                _rankings[chunkId] = places = [];
            }

            if (places.All(place => place.Source != source))
            {
                places.Add(new RagResultSource(source, rank, score));
            }
        }
    }

    public IReadOnlyList<RagResultSource> SourcesOf(string? chunkId)
        => chunkId is not null && _rankings.TryGetValue(chunkId, out var places) ? [.. places] : [];

    public void SkipScoreFloor() => ScoreFloorSkipped = true;

    public void FloorRemoved(int count) => RemovedByScoreFloor += count;

    public RagSearchSummary ToSummary()
        => new([.. _requested], [.. _answered], [.. _degradations], RemovedByScoreFloor, ScoreFloorSkipped);
}
