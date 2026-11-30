using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>
/// Memory-side adapter over the shared <see cref="IReranker"/>: it maps the candidates to the shared shape, asks the reranker for
/// an order and maps back. The reranker decides the ORDER only: every memory keeps its retrieval score (a reranker's own score is a
/// synthetic rank, not a relevance), its referenced chunks and its metadata. A memory the reranker leaves out follows the others in
/// its original order, and candidates beyond <see cref="MemoryRetrievalLimits.MaxRerankCandidates"/> are not sent at all.
/// </summary>
public sealed class MemoryRerankerAdapter
{
    private readonly IReranker _reranker;

    /// <summary>Creates the adapter over the reranker.</summary>
    public MemoryRerankerAdapter(IReranker reranker)
    {
        _reranker = reranker;
    }

    /// <summary>Reorders the candidates for the query with the reranker.</summary>
    public async Task<IReadOnlyList<MemorySearchResult>> RerankAsync(
        IReadOnlyList<MemorySearchResult> candidates,
        string query,
        CancellationToken cancellationToken = default)
        => (await RerankWithOutcomeAsync(candidates, query, cancellationToken)).Results;

    /// <summary>Like <see cref="RerankAsync"/>, and says whether the reranker changed anything (a blocked budget returns the candidates untouched).</summary>
    public async Task<MemoryRerankResult> RerankWithOutcomeAsync(
        IReadOnlyList<MemorySearchResult> candidates,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
        {
            return new MemoryRerankResult(candidates, Applied: false);
        }

        var window = candidates.Take(MemoryRetrievalLimits.MaxRerankCandidates).ToList();
        var rankedCandidates = window
            .Select(r => new RankedResult(
                r.Id,
                r.Content,
                r.Score,
                "memory",
                new Dictionary<string, object>
                {
                    ["sessionId"] = r.SessionId,
                    ["category"] = r.Category,
                    ["importance"] = r.Importance,
                    ["reason"] = r.Reason ?? "",
                    ["createdAt"] = r.CreatedAt?.ToString("o") ?? "",
                    ["referencedChunks"] = r.ReferencedChunks ?? new List<ReferencedChunk>()
                }))
            .ToList();

        var reranked = await _reranker.RerankAsync(query, rankedCandidates, cancellationToken);
        if (ReferenceEquals(reranked, rankedCandidates))
        {
            // The reranker declined (a used-up budget): nothing was reordered.
            return new MemoryRerankResult(candidates, Applied: false);
        }

        var byId = new Dictionary<string, MemorySearchResult>(StringComparer.Ordinal);
        foreach (var candidate in window)
        {
            byId.TryAdd(candidate.Id, candidate);
        }

        var ordered = new List<MemorySearchResult>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in reranked)
        {
            if (byId.TryGetValue(item.Id, out var original) && seen.Add(item.Id))
            {
                ordered.Add(original);
            }
        }

        foreach (var candidate in window)
        {
            if (seen.Add(candidate.Id))
            {
                ordered.Add(candidate);
            }
        }

        for (var i = window.Count; i < candidates.Count; i++)
        {
            ordered.Add(candidates[i]);
        }

        return new MemoryRerankResult(ordered, Applied: true);
    }
}

/// <summary>The list after a rerank and whether the reranker reordered it.</summary>
public sealed record MemoryRerankResult(IReadOnlyList<MemorySearchResult> Results, bool Applied);
