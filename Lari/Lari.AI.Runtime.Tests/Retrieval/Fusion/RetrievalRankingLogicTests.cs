using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Fusion;

/// <summary>Logic checks of fusion, reranking and the hybrid retrieval service: empty inputs, duplicates, bounds, tie order, parsing and unicode.</summary>
public sealed class RetrievalRankingLogicTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RankedResult R(string id, double score, string content = "") => new(id, content.Length > 0 ? content : $"content {id}", score, "x");

    private static IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> One(string source, params RankedResult[] results)
        => new Dictionary<string, IReadOnlyList<RankedResult>> { [source] = results };

    private sealed class FixedChatClient(string answer) : IChatClient
    {
        public string? LastPrompt { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            LastPrompt = string.Join("\n", messages.Select(message => message.Text));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    // ---- reciprocal rank fusion --------------------------------------------------------------------------------------

    [Fact]
    public void Rrf_ARepeatedIdInOneSourceCountsOnceAtItsBestRank()
    {
        var fused = new ReciprocalRankFusion().Fuse(One("vector", R("a", 0.9), R("a", 0.8), R("b", 0.7)), 5);

        Assert.Equal(1.0 / 61, fused.Single(result => result.Id == "a").Score, 12);
        Assert.Equal(1.0 / 63, fused.Single(result => result.Id == "b").Score, 12);
    }

    [Fact]
    public void Rrf_AChunkInTwoSourcesSumsBothContributions()
    {
        var sources = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [R("a", 0.9), R("b", 0.8)],
            ["keyword"] = [R("b", 3), R("c", 1)]
        };

        var fused = new ReciprocalRankFusion(60).Fuse(sources, 5);

        Assert.Equal("b", fused[0].Id);
        Assert.Equal(1.0 / 62 + 1.0 / 61, fused[0].Score, 12);
    }

    [Fact]
    public void Rrf_NoSourcesOrEmptySourcesGiveNothing_AndTopKCapsTheList()
    {
        Assert.Empty(new ReciprocalRankFusion().Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>(), 5));
        Assert.Empty(new ReciprocalRankFusion().Fuse(One("vector"), 5));
        Assert.Equal(2, new ReciprocalRankFusion().Fuse(One("vector", R("a", 1), R("b", 1), R("c", 1)), 2).Count);
        Assert.Empty(new ReciprocalRankFusion().Fuse(One("vector", R("a", 1)), 0));
    }

    [Fact]
    public void Rrf_TiesKeepTheOrderTheSourceGaveThem_AndAreDeterministic()
    {
        var sources = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [R("first", 0.9)],
            ["keyword"] = [R("second", 0.9)]
        };

        var runs = Enumerable.Range(0, 5).Select(_ => string.Join(",", new ReciprocalRankFusion().Fuse(sources, 5).Select(result => result.Id))).Distinct().ToArray();

        Assert.Equal(["first,second"], runs);
    }

    // ---- weighted linear fusion -------------------------------------------------------------------------------------

    [Fact]
    public void Weighted_WithoutAnyConfiguredWeightTheScoresAreFinite()
    {
        var fused = new WeightedLinearFusion(new Dictionary<string, double>()).Fuse(One("vector", R("a", 0.9), R("b", 0.1)), 5);

        Assert.All(fused, result => Assert.True(double.IsFinite(result.Score), $"{result.Id} scored {result.Score}"));
        Assert.Equal("a", fused[0].Id);
    }

    [Fact]
    public void Weighted_ARepeatedIdInOneSourceDoesNotCountTwice()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 1.0 });

        var fused = fusion.Fuse(One("vector", R("a", 1.0), R("a", 1.0), R("b", 0.5)), 5);

        Assert.Equal(1.0, fused.Single(result => result.Id == "a").Score, 12);
    }

    [Fact]
    public void Weighted_ASourceWithEqualScoresNormalizesToOne_AndAnEmptySourceIsIgnored()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 0.6, ["keyword"] = 0.4 });
        var sources = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [R("a", 0.7), R("b", 0.7)],
            ["keyword"] = []
        };

        var fused = fusion.Fuse(sources, 5);

        Assert.All(fused, result => Assert.Equal(0.6, result.Score, 12));
    }

    [Fact]
    public void Weighted_AWeightedSourceOutweighsALighterOneOnTheSameCandidates()
    {
        var sources = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [R("v", 0.9), R("k", 0.1)],
            ["keyword"] = [R("k", 9), R("v", 1)]
        };

        var vectorHeavy = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 0.9, ["keyword"] = 0.1 }).Fuse(sources, 5);
        var keywordHeavy = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 0.1, ["keyword"] = 0.9 }).Fuse(sources, 5);

        Assert.Equal("v", vectorHeavy[0].Id);
        Assert.Equal("k", keywordHeavy[0].Id);
    }

    // ---- graph + vector fusion ---------------------------------------------------------------------------------------

    [Fact]
    public void GraphVector_RejectsNegativeAndAllZeroWeights()
    {
        Assert.Throws<ArgumentException>(() => new GraphVectorFusion(-0.1, 0.5));
        Assert.Throws<ArgumentException>(() => new GraphVectorFusion(0, 0));
    }

    [Fact]
    public void GraphVector_AZeroWeightSourceNeverOutranksTheWeightedOne_ButIsKeptWhenAlone()
    {
        var fusion = new GraphVectorFusion(1, 0);
        var both = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [R("v", 0.9)],
            ["graph"] = [R("g", 1)]
        };

        Assert.Equal("v", fusion.Fuse(both, 5)[0].Id);
        Assert.Equal("g", fusion.Fuse(One("graph", R("g", 1)), 5).Single().Id);
    }

    // ---- heuristic reranker -----------------------------------------------------------------------------------------

    [Fact]
    public async Task HeuristicReranker_EmptyCandidatesAndAnEmptyQueryAreHarmless()
    {
        var reranker = new HeuristicReranker();

        Assert.Empty(await reranker.RerankAsync("query", [], Ct));
        var unchanged = await reranker.RerankAsync("", [R("a", 0.5), R("b", 0.4)], Ct);
        Assert.Equal(["a", "b"], unchanged.Select(result => result.Id));
        Assert.Equal([0.5, 0.4], unchanged.Select(result => result.Score));
    }

    [Fact]
    public async Task HeuristicReranker_TheBoostIsBoundedAndKeywordStuffingDoesNotHelp()
    {
        var reranker = new HeuristicReranker();
        var stuffed = string.Join(' ', Enumerable.Repeat("refund policy", 500));

        var ranked = await reranker.RerankAsync("refund policy", [R("plain", 0.5, "refund policy"), R("stuffed", 0.5, stuffed)], Ct);

        Assert.All(ranked, result => Assert.Equal(0.75, result.Score, 12));
    }

    [Fact]
    public async Task HeuristicReranker_MatchesUnicodeWordsInAnyCaseAndOnNormalizationForms()
    {
        var reranker = new HeuristicReranker();
        var composed = "café menu";
        var decomposed = "café menu";

        var ranked = await reranker.RerankAsync("CAFÉ", [R("none", 0.5, "tea only"), R("nfc", 0.5, composed), R("nfd", 0.5, decomposed)], Ct);

        Assert.Equal(0.5, ranked.Single(result => result.Id == "none").Score, 12);
        Assert.Equal(0.75, ranked.Single(result => result.Id == "nfc").Score, 12);
        Assert.Equal(0.75, ranked.Single(result => result.Id == "nfd").Score, 12);
    }

    [Fact]
    public void LexicalTokenizer_KeepsNonLatinWordsWholeAndTreatsNormalizationFormsAlike()
    {
        Assert.Contains("日本語", LexicalTokenizer.Tokenize("日本語, test"));
        Assert.Contains("café", LexicalTokenizer.Tokenize("café"));
        Assert.Contains("हिन्दी", LexicalTokenizer.Tokenize("हिन्दी text"));
        Assert.Empty(LexicalTokenizer.Tokenize(null));
        Assert.Empty(LexicalTokenizer.Tokenize("?! ... --"));
    }

    // ---- chat model reranker ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("[2, 0, 1]")]
    [InlineData("2\n0\n1")]
    [InlineData("2; 0; 1")]
    [InlineData("(2,0,1)")]
    public async Task ChatReranker_ParsesTheCommonWaysAModelWritesAList(string answer)
    {
        var reranker = new ChatModelReranker(new FixedChatClient(answer));

        var ranked = await reranker.RerankAsync("q", [R("c0", 0.5), R("c1", 0.5), R("c2", 0.5)], Ct);

        Assert.Equal(["c2", "c0", "c1"], ranked.Select(result => result.Id));
    }

    [Fact]
    public async Task ChatReranker_ScoresFallStrictlyWithTheRankAndStayInsideZeroAndOne()
    {
        var reranker = new ChatModelReranker(new FixedChatClient("1,0,2"));

        var ranked = await reranker.RerankAsync("q", [R("c0", 0.5), R("c1", 0.5), R("c2", 0.5)], Ct);

        Assert.True(ranked[0].Score > ranked[1].Score && ranked[1].Score > ranked[2].Score);
        Assert.All(ranked, result => Assert.InRange(result.Score, 0.0001, 1.0));
    }

    [Theory]
    [InlineData("")]
    [InlineData("I cannot rank these.")]
    [InlineData("7,8,9")]
    [InlineData("-1,-2")]
    public async Task ChatReranker_AnUnusableAnswerKeepsTheOriginalOrderAndEveryCandidate(string answer)
    {
        var reranker = new ChatModelReranker(new FixedChatClient(answer));

        var ranked = await reranker.RerankAsync("q", [R("c0", 0.5), R("c1", 0.5), R("c2", 0.5)], Ct);

        Assert.Equal(["c0", "c1", "c2"], ranked.Select(result => result.Id));
    }

    [Fact]
    public async Task ChatReranker_NoCandidatesMakesNoModelCall()
    {
        var client = new FixedChatClient("0");

        Assert.Empty(await new ChatModelReranker(client).RerankAsync("q", [], Ct));
        Assert.Null(client.LastPrompt);
    }

    [Fact]
    public void ChatReranker_TheExcerptNeverSplitsASurrogatePair()
    {
        var content = new string('a', 199) + "\U0001F600" + "tail";

        var excerpt = ChatModelReranker.Excerpt(content);

        Assert.Equal(199, excerpt.Length);
        Assert.False(char.IsHighSurrogate(excerpt[^1]));
        Assert.Equal("short", ChatModelReranker.Excerpt("short"));
        Assert.Equal(string.Empty, ChatModelReranker.Excerpt(null));
        Assert.Equal(200, ChatModelReranker.Excerpt(new string('b', 500)).Length);
    }

    // ---- hybrid retrieval service ----------------------------------------------------------------------------------

    private sealed class ReverseReranker : IReranker
    {
        public string Name => "reverse";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>(candidates.Reverse().ToArray());
    }

    private sealed class ThrowingReranker : IReranker
    {
        public string Name => "throwing";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("model down");
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> Ranked(int count)
        => One("vector", Enumerable.Range(0, count).Select(i => R($"r{i}", 1.0 - i * 0.01)).ToArray());

    [Theory]
    [InlineData(5, 3, 3)]
    [InlineData(3, 5, 3)]
    [InlineData(5, 5, 5)]
    public async Task Hybrid_ReturnsAtMostTheSmallerOfTheRequestAndTheConfiguredMaximum(int topK, int maxResults, int expected)
    {
        var service = new HybridRetrievalService(new ReciprocalRankFusion(), maxResults: maxResults);

        Assert.Equal(expected, (await service.RetrieveAsync("q", Ranked(30), topK, Ct)).Count);
    }

    [Fact]
    public async Task Hybrid_ARequestBelowOneIsRaisedToOneNotToZero_AndTheCeilingIsOneHundred()
    {
        var service = new HybridRetrievalService(new ReciprocalRankFusion(), maxResults: 500);

        Assert.Single(await service.RetrieveAsync("q", Ranked(30), 0, Ct));
        Assert.Equal(100, (await service.RetrieveAsync("q", Ranked(150), 1000, Ct)).Count);
    }

    [Fact]
    public async Task Hybrid_TheRerankerReordersOnlyTheFusedTopK()
    {
        var service = new HybridRetrievalService(new ReciprocalRankFusion(), new ReverseReranker(), maxResults: 3);

        var results = await service.RetrieveAsync("q", Ranked(10), 3, Ct);

        // The reranker never sees r3..r9: it can only reorder the three the fusion kept.
        Assert.Equal(["r2", "r1", "r0"], results.Select(result => result.Id));
    }

    [Fact]
    public async Task Hybrid_AFailingRerankerKeepsTheFusedOrder_AndASingleResultSkipsTheReranker()
    {
        var failing = new HybridRetrievalService(new ReciprocalRankFusion(), new ThrowingReranker(), maxResults: 3);
        var single = new HybridRetrievalService(new ReciprocalRankFusion(), new ThrowingReranker(), maxResults: 1);

        Assert.Equal(["r0", "r1", "r2"], (await failing.RetrieveAsync("q", Ranked(10), 3, Ct)).Select(result => result.Id));
        Assert.Equal(["r0"], (await single.RetrieveAsync("q", Ranked(10), 3, Ct)).Select(result => result.Id));
    }

    [Fact]
    public async Task Hybrid_NoSourcesGiveAnEmptyResult()
    {
        var service = new HybridRetrievalService(new ReciprocalRankFusion(), new ReverseReranker());

        Assert.Empty(await service.RetrieveAsync("q", new Dictionary<string, IReadOnlyList<RankedResult>>(), 5, Ct));
    }
}
