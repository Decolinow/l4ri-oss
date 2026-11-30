using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval;

namespace Lari.AI.Runtime.Retrieval.Reranking;

/// <summary>
/// A reranker that scores the results by the keywords they share with the query, without calling a model.
/// </summary>
public sealed class HeuristicReranker : IReranker
{
    // the boost used to be unbounded
    // (1 + matchCount * 0.05) with no cap and no normalization by query size,
    // so a long, keyword-stuffed document could accumulate an arbitrarily large
    // multiplier just by containing many query words. Normalizing by the
    // fraction of *distinct* query terms matched (capped at 1.0) and bounding
    // the resulting boost removes both the keyword-stuffing bias and the
    // unbounded growth.
    private const double MaxBoostFraction = 0.5;

    /// <inheritdoc />
    public string Name => "HeuristicReranker";

    /// <inheritdoc />
    public Task<IReadOnlyList<RankedResult>> RerankAsync(
        string query,
        IReadOnlyList<RankedResult> candidates,
        CancellationToken cancellationToken = default)
    {
        // Whole-word tokenization (not raw space-split) so punctuation-attached
        // terms ("pricing?", "score.") still match their bare form.
        var queryTerms = LexicalTokenizer.Tokenize(query);

        var reranked = candidates
            .Select(c =>
            {
                var contentTerms = LexicalTokenizer.Tokenize(c.Content);
                var matchCount = queryTerms.Count(contentTerms.Contains);
                var matchRatio = queryTerms.Count == 0 ? 0.0 : (double)matchCount / queryTerms.Count;
                var termBoost = 1.0 + (Math.Min(matchRatio, 1.0) * MaxBoostFraction);
                return new RankedResult(
                    c.Id, c.Content, c.Score * termBoost, Name, c.Metadata);
            })
            .OrderByDescending(r => r.Score)
            .ToArray();

        return Task.FromResult<IReadOnlyList<RankedResult>>(reranked);
    }
}
