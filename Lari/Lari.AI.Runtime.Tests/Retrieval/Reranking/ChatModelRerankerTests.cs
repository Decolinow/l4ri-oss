using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Reranking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Reranking;

/// <summary>
/// ChatModelReranker's response parsing silently
/// padded missing indices back in original order with no log signal, and did
/// not dedupe a repeated index in the LLM's response — the latter was a real
/// correctness bug (a repeated index produced a duplicate entry in the final
/// ranking, since the old padding step only filled in indices that were never
/// mentioned at all). These tests pin the corrected dedup + logging behavior.
/// </summary>
public sealed class ChatModelRerankerTests
{
    private static readonly List<RankedResult> Candidates =
    [
        new("doc-0", "content 0", 0.5, "test"),
        new("doc-1", "content 1", 0.5, "test"),
        new("doc-2", "content 2", 0.5, "test")
    ];

    [Fact]
    public async Task RerankAsync_WellFormedResponse_OrdersByReturnedRankingAndLogsNothing()
    {
        var chatClient = new FakeChatClient("2,0,1");
        var logger = new CapturingLogger<ChatModelReranker>();
        var reranker = new ChatModelReranker(chatClient, logger);

        var reranked = await reranker.RerankAsync("query", Candidates, TestContext.Current.CancellationToken);

        Assert.Equal(["doc-2", "doc-0", "doc-1"], reranked.Select(r => r.Id));
        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task RerankAsync_ResponseWithRepeatedIndex_DoesNotProduceDuplicateEntry()
    {
        // Before the fix, "2,2,0" produced a 4-element ranking (doc-2 appearing
        // twice) because the padding step only filled in the index never
        // mentioned at all (index 1), without noticing index 2 was duplicated.
        var chatClient = new FakeChatClient("2,2,0");
        var logger = new CapturingLogger<ChatModelReranker>();
        var reranker = new ChatModelReranker(chatClient, logger);

        var reranked = await reranker.RerankAsync("query", Candidates, TestContext.Current.CancellationToken);

        Assert.Equal(Candidates.Count, reranked.Count);
        Assert.Equal(Candidates.Count, reranked.Select(r => r.Id).Distinct().Count());
        Assert.NotEmpty(logger.Warnings);
    }

    [Fact]
    public async Task RerankAsync_ResponseWithNonNumericTokens_FillsMissingAndLogsWarning()
    {
        var chatClient = new FakeChatClient("2, banana, 0");
        var logger = new CapturingLogger<ChatModelReranker>();
        var reranker = new ChatModelReranker(chatClient, logger);

        var reranked = await reranker.RerankAsync("query", Candidates, TestContext.Current.CancellationToken);

        Assert.Equal(Candidates.Count, reranked.Count);
        Assert.Equal(Candidates.Count, reranked.Select(r => r.Id).Distinct().Count());
        Assert.NotEmpty(logger.Warnings);
    }

    [Fact]
    public async Task RerankAsync_EmptyResponse_FallsBackToOriginalOrderAndLogsWarning()
    {
        var chatClient = new FakeChatClient("");
        var logger = new CapturingLogger<ChatModelReranker>();
        var reranker = new ChatModelReranker(chatClient, logger);

        var reranked = await reranker.RerankAsync("query", Candidates, TestContext.Current.CancellationToken);

        Assert.Equal(Candidates.Select(c => c.Id), reranked.Select(r => r.Id));
        Assert.NotEmpty(logger.Warnings);
    }

    private sealed class FakeChatClient(string response) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
