using System.Text.Json;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Distribution.Memory.Contracts;
using Lari.AI.Distribution.Memory.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Memory.Tests;

/// <summary>
/// Phase 3.3: the module-plane <see cref="MemoryRankInvocationHandler"/> —
/// wraps the worker's own <see cref="Lari.AI.Core.Memory.Ports.IMemoryResultRanker"/>
/// unmodified.
/// </summary>
public sealed class MemoryRankInvocationHandlerTests
{
    [Fact]
    public async Task HandleAsync_Rank_DeserializesThePayloadAndReturnsTheRankedResults()
    {
        var ranker = new FakeMemoryResultRanker();
        var handler = new MemoryRankInvocationHandler(ranker);
        var payload = new MemoryRankRequestPayload(
            1,
            "conv-1",
            new Dictionary<string, IReadOnlyList<MemorySearchResult>>
            {
                ["vector-a"] = [Result("m-1", 0.9), Result("m-2", 0.4)],
            },
            Policy());

        var response = await handler.HandleAsync(BuildRequest("rank", payload), TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var ranked = JsonSerializer.Deserialize<MemoryRankResponsePayload>(response.Payload.Span)!;
        Assert.Equal(new[] { "m-1", "m-2" }, ranked.Ranked.Select(r => r.Id));
        Assert.Equal(new[] { "m-1", "m-2" }, ranker.LastRanked);
    }

    [Fact]
    public async Task HandleAsync_Rank_AppliesThePoliciesTopKTrimming()
    {
        var ranker = new FakeMemoryResultRanker();
        var handler = new MemoryRankInvocationHandler(ranker);
        var payload = new MemoryRankRequestPayload(
            1,
            "conv-1",
            new Dictionary<string, IReadOnlyList<MemorySearchResult>>
            {
                ["vector-a"] = [Result("m-1", 0.9), Result("m-2", 0.4), Result("m-3", 0.2)],
            },
            Policy(FinalTopK: 2));

        var response = await handler.HandleAsync(BuildRequest("rank", payload), TestContext.Current.CancellationToken);

        var ranked = JsonSerializer.Deserialize<MemoryRankResponsePayload>(response.Payload.Span)!;
        Assert.Equal(new[] { "m-1", "m-2" }, ranked.Ranked.Select(r => r.Id));
    }

    [Fact]
    public async Task HandleAsync_UnknownOperation_ReturnsAFailureResponse_NotAnException()
    {
        var handler = new MemoryRankInvocationHandler(new FakeMemoryResultRanker());
        var request = BuildRequest("delete-everything", new { });

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    [Fact]
    public async Task HandleAsync_WhenTheRankerThrows_ReturnsAFailureResponse_NotAnUnhandledException()
    {
        var ranker = new FakeMemoryResultRanker { ThrowOnRank = new InvalidOperationException("boom") };
        var handler = new MemoryRankInvocationHandler(ranker);
        var payload = new MemoryRankRequestPayload(1, "conv-1", new Dictionary<string, IReadOnlyList<MemorySearchResult>>(), Policy());

        var response = await handler.HandleAsync(BuildRequest("rank", payload), TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Contains("boom", response.ErrorMessage);
    }

    [Fact]
    public void HandleStreamAsync_IsNotSupported()
    {
        var handler = new MemoryRankInvocationHandler(new FakeMemoryResultRanker());
        var payload = new MemoryRankRequestPayload(1, "conv-1", new Dictionary<string, IReadOnlyList<MemorySearchResult>>(), Policy());

        Assert.Throws<NotSupportedException>(() =>
            handler.HandleStreamAsync(BuildRequest("rank", payload), TestContext.Current.CancellationToken));
    }

    private static MemorySearchResult Result(string id, double score)
        => new(id, $"content of {id}", score, "session-1", "category", 3, "reason", DateTimeOffset.UtcNow);

    private static MemoryRankingPolicy Policy(int FinalTopK = 5)
        => MemoryRankingPolicy.CreateDefault("tenant-a") with { FinalTopK = FinalTopK };

    private static ModuleInvocationRequest BuildRequest(string operation, object payload)
        => new(
            "tenant-a",
            "memory",
            operation,
            Guid.NewGuid().ToString("N"),
            new TenantClaim("tenant-a", "memory", operation, "cluster-a", DateTimeOffset.UtcNow.AddSeconds(30), "nonce", "sig"),
            JsonSerializer.SerializeToUtf8Bytes(payload));
}
