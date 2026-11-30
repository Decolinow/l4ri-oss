using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class HybridRetrievalServiceTests
{
    [Fact]
    public async Task RetrieveAsync_WhenTheRerankerThrows_ReturnsTheFusedOrder()
    {
        var service = new HybridRetrievalService(
            new ReciprocalRankFusion(),
            new ThrowingReranker(new HttpRequestException("provider down")));

        var results = await service.RetrieveAsync("q", Candidates(), 5, TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b"], results.Select(r => r.Id));
    }

    [Fact]
    public async Task RetrieveAsync_WhenTheCallerCancelsDuringReranking_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var service = new HybridRetrievalService(
            new ReciprocalRankFusion(),
            new ThrowingReranker(new OperationCanceledException(cts.Token)),
            logger: NullLogger.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RetrieveAsync("q", Candidates(), 5, cts.Token));
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> Candidates()
        => new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("a", "content a", 0.9, "vector"), new RankedResult("b", "content b", 0.8, "vector")]
        };

    private sealed class ThrowingReranker(Exception exception) : IReranker
    {
        public string Name => "throwing";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(
            string query,
            IReadOnlyList<RankedResult> candidates,
            CancellationToken cancellationToken = default)
            => throw exception;
    }
}
