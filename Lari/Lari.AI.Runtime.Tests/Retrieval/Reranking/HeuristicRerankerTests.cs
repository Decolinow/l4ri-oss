using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Reranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Reranking;

/// <summary>
/// HeuristicReranker used raw space-splitting
/// (punctuation stayed attached, so "pricing?" never matched "pricing") and an
/// unbounded, unnormalized boost (1 + matchCount * 0.05) that favored long,
/// keyword-stuffed documents. These tests pin the corrected whole-word
/// tokenization and bounded, query-length-normalized boost.
/// </summary>
public sealed class HeuristicRerankerTests
{
    [Fact]
    public async Task RerankAsync_PunctuationAttachedTerm_StillMatchesBareForm()
    {
        var reranker = new HeuristicReranker();
        var candidates = new List<RankedResult>
        {
            new("doc-1", "What is the pricing?", 0.5, "test"),
            new("doc-2", "Unrelated content here", 0.5, "test")
        };

        var reranked = await reranker.RerankAsync("pricing", candidates, TestContext.Current.CancellationToken);

        var doc1 = reranked.Single(r => r.Id == "doc-1");
        var doc2 = reranked.Single(r => r.Id == "doc-2");
        Assert.True(doc1.Score > doc2.Score);
    }

    [Fact]
    public async Task RerankAsync_KeywordStuffedLongDocument_DoesNotGetUnboundedBoost()
    {
        var reranker = new HeuristicReranker();
        var stuffed = string.Join(" ", Enumerable.Repeat("pricing", 50));
        var candidates = new List<RankedResult>
        {
            new("stuffed", stuffed, 0.5, "test"),
            new("concise", "our pricing is simple", 0.5, "test")
        };

        var reranked = await reranker.RerankAsync("pricing", candidates, TestContext.Current.CancellationToken);

        // Both documents match the single query term "pricing" exactly once in
        // distinct-term terms. Repeating it 50 times must not earn the stuffed
        // document a larger boost than mentioning it once (boost is driven by
        // the distinct-term match ratio, not by raw occurrence count — the
        // previous implementation counted every content-word occurrence that
        // matched the query, so 50 repeats of a matched word inflated the count
        // to 50 instead of 1).
        var stuffedResult = reranked.Single(r => r.Id == "stuffed");
        var conciseResult = reranked.Single(r => r.Id == "concise");
        Assert.Equal(conciseResult.Score, stuffedResult.Score, precision: 10);
    }

    [Fact]
    public async Task RerankAsync_BoostIsCapped()
    {
        var reranker = new HeuristicReranker();
        var candidates = new List<RankedResult>
        {
            new("doc-1", "alpha beta gamma delta", 1.0, "test")
        };

        var reranked = await reranker.RerankAsync("alpha beta gamma delta", candidates, TestContext.Current.CancellationToken);

        // Full match on every query term at base score 1.0 must not exceed the
        // defined max boost fraction (1.0 * (1 + 0.5) = 1.5).
        Assert.Equal(1.5, reranked[0].Score, precision: 10);
    }

    [Fact]
    public async Task RerankAsync_NoMatchingTerms_ScoreUnchanged()
    {
        var reranker = new HeuristicReranker();
        var candidates = new List<RankedResult> { new("doc-1", "completely unrelated", 0.6, "test") };

        var reranked = await reranker.RerankAsync("azure kubernetes", candidates, TestContext.Current.CancellationToken);

        Assert.Equal(0.6, reranked[0].Score, precision: 10);
    }

    [Fact]
    public async Task RerankAsync_FunctionWordsOfTheQueryDoNotEarnABoost()
    {
        var reranker = new HeuristicReranker();
        var candidates = new List<RankedResult> { new("doc-1", "what is the weather", 0.6, "test") };

        var reranked = await reranker.RerankAsync("what is the pricing", candidates, TestContext.Current.CancellationToken);

        Assert.Equal(0.6, reranked[0].Score, precision: 10);
    }

    [Fact]
    public async Task RerankAsync_AccentsDoNotBlockAMatchAndEqualScoresKeepTheInputOrder()
    {
        var reranker = new HeuristicReranker();
        var candidates = new List<RankedResult>
        {
            new("first", "irrelevant", 0.5, "test"),
            new("second", "politica de reembolso", 0.5 / 1.5, "test"),
            new("third", "irrelevant too", 0.5, "test")
        };

        var reranked = await reranker.RerankAsync("política de reembolso", candidates, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "first", "second", "third" }, reranked.Select(r => r.Id).ToArray());
    }
}
