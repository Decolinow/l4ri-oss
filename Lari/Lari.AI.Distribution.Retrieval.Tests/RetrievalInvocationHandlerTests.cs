using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Distribution.Retrieval.Contracts;
using Lari.AI.Distribution.Retrieval.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Retrieval.Tests;

/// <summary>
/// Phase 2.3: the module-plane <see cref="RetrievalInvocationHandler"/> —
/// wraps the worker's own <see cref="Lari.AI.Core.Retrieval.Ports.IRagService"/>
/// unmodified.
/// </summary>
public sealed class RetrievalInvocationHandlerTests
{
    [Fact]
    public async Task HandleAsync_Search_DeserializesThePayloadAndReturnsTheResults()
    {
        var ragService = new FakeRagService
        {
            ResultsToReturn = [new RagQueryResult("hello world", 0.8, new Dictionary<string, object>())],
        };
        var handler = new RetrievalInvocationHandler(ragService);
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null));

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var payload = JsonSerializer.Deserialize<RetrievalSearchResponsePayload>(response.Payload.Span)!;
        Assert.Single(payload.Results);
        Assert.Equal("hello world", payload.Results[0].Content);
    }

    [Fact]
    public async Task HandleAsync_SearchWithAFilter_ForwardsTheFilterToTheRagService()
    {
        var ragService = new FakeRagService();
        var handler = new RetrievalInvocationHandler(ragService);
        var filter = new Dictionary<string, object> { ["category"] = "docs" };
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, filter));

        await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(ragService.LastSearch!.Value.Filter);
    }

    [Fact]
    public async Task HandleAsync_Ingest_ForwardsDocumentsToTheRagService()
    {
        var ragService = new FakeRagService();
        var handler = new RetrievalInvocationHandler(ragService);
        var documents = new[] { new RagDocument("doc-1", "content") };
        var request = BuildRequest("ingest", new RetrievalIngestRequestPayload(1, "coll", documents));

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Single(ragService.Ingested);
    }

    [Fact]
    public async Task HandleAsync_UnknownOperation_ReturnsAFailureResponse_NotAnException()
    {
        var handler = new RetrievalInvocationHandler(new FakeRagService());
        var request = BuildRequest("delete-everything", new { });

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    [Fact]
    public async Task HandleAsync_WhenTheRagServiceThrows_ReturnsAFailureResponse_NotAnUnhandledException()
    {
        var ragService = new FakeRagService { ThrowOnSearch = new InvalidOperationException("boom") };
        var handler = new RetrievalInvocationHandler(ragService);
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null));

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Contains("boom", response.ErrorMessage);
    }

    [Fact]
    public void HandleStreamAsync_IsNotSupported()
    {
        var handler = new RetrievalInvocationHandler(new FakeRagService());
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null));

        Assert.Throws<NotSupportedException>(() => handler.HandleStreamAsync(request, TestContext.Current.CancellationToken));
    }

    private static ModuleInvocationRequest BuildRequest(string operation, object payload)
        => new(
            "tenant-a",
            "retrieval",
            operation,
            Guid.NewGuid().ToString("N"),
            new TenantClaim("tenant-a", "retrieval", operation, "cluster-a", DateTimeOffset.UtcNow.AddSeconds(30), "nonce", "sig"),
            JsonSerializer.SerializeToUtf8Bytes(payload));
}
