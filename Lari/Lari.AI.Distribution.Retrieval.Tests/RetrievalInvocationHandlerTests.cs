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
        var handler = CreateHandler(ragService);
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
        var handler = CreateHandler(ragService);
        var filter = new Dictionary<string, object> { ["category"] = "docs" };
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, filter));

        await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.NotNull(ragService.LastSearch!.Value.Filter);
    }

    [Fact]
    public async Task HandleAsync_Ingest_ForwardsDocumentsToTheRagService()
    {
        var ragService = new FakeRagService();
        var handler = CreateHandler(ragService);
        var documents = new[] { new RagDocument("doc-1", "content") };
        var request = BuildRequest("ingest", new RetrievalIngestRequestPayload(1, "coll", documents));

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Single(ragService.Ingested);
    }

    [Fact]
    public async Task HandleAsync_GivesTheRagServiceMetadataAndFilterValuesAsTheirOwnTypes()
    {
        var ragService = new FakeRagService();
        var handler = CreateHandler(ragService);
        var ct = TestContext.Current.CancellationToken;
        var values = new Dictionary<string, object>
        {
            ["chunkIndex"] = 3, ["score"] = 1.5, ["draft"] = true, ["title"] = "Refunds",
        };

        await handler.HandleAsync(
            BuildRequest("ingest", new RetrievalIngestRequestPayload(1, "coll", [new RagDocument("d", "c", values)])), ct);
        await handler.HandleAsync(BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "q", 5, values)), ct);

        foreach (var received in new[] { Assert.Single(ragService.Ingested).Metadata!, ragService.LastSearch!.Value.Filter! })
        {
            Assert.Equal(3L, received["chunkIndex"]);
            Assert.Equal(1.5, received["score"]);
            Assert.Equal(true, received["draft"]);
            Assert.Equal("Refunds", received["title"]);
        }
    }

    [Fact]
    public async Task HandleAsync_UnknownOperation_ReturnsAFailureResponse_NotAnException()
    {
        var handler = CreateHandler(new FakeRagService());
        var request = BuildRequest("delete-everything", new { });

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    [Fact]
    public async Task HandleAsync_WhenTheRagServiceThrows_ReturnsAFailureResponse_NotAnUnhandledException()
    {
        var ragService = new FakeRagService { ThrowOnSearch = new InvalidOperationException("boom") };
        var handler = CreateHandler(ragService);
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null));

        var response = await handler.HandleAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Contains("boom", response.ErrorMessage);
    }

    [Fact]
    public void HandleStreamAsync_IsNotSupported()
    {
        var handler = CreateHandler(new FakeRagService());
        var request = BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null));

        Assert.Throws<NotSupportedException>(() => handler.HandleStreamAsync(request, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("search")]
    [InlineData("ingest")]
    public async Task HandleAsync_ForACollectionTheTenantDoesNotOwn_TouchesNothing(string operation)
    {
        var ragService = new FakeRagService();
        var handler = CreateHandler(ragService);
        object payload = operation == "search"
            ? new RetrievalSearchRequestPayload(1, "coll", "hello", 5, null)
            : new RetrievalIngestRequestPayload(1, "coll", [new RagDocument("d", "c")]);

        var response = await handler.HandleAsync(
            BuildRequest(operation, payload, "tenant-b"), TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(RetrievalInvocationHandler.CollectionNotFoundCode, response.ErrorCode);
        Assert.Null(ragService.LastSearch);
        Assert.Empty(ragService.Ingested);
    }

    [Theory]
    [InlineData("openai", "large", "openai", "large")]
    [InlineData(null, null, "record-module", "record-model")]
    public async Task HandleAsync_BuildsTheServiceWithTheModuleAndModelOfTheRequestOrTheCollection(
        string? module, string? model, string expectedModule, string expectedModel)
    {
        var factory = new FakeRagServiceFactory(new FakeRagService());
        var handler = new RetrievalInvocationHandler(
            factory, null!,
            new FakeCollectionResolver { EmbeddingModuleName = "record-module", EmbeddingModel = "record-model" },
            new RetrievalUsageCollector());

        await handler.HandleAsync(
            BuildRequest("search", new RetrievalSearchRequestPayload(1, "coll", "q", 5, null, module, model)),
            TestContext.Current.CancellationToken);

        Assert.Equal(("tenant-a", expectedModule, expectedModel), factory.LastCreate);
    }

    private static RetrievalInvocationHandler CreateHandler(FakeRagService ragService)
        => new(new FakeRagServiceFactory(ragService), null!, new FakeCollectionResolver(), new RetrievalUsageCollector());

    private static ModuleInvocationRequest BuildRequest(string operation, object payload, string tenantId = "tenant-a")
        => new(
            tenantId,
            "retrieval",
            operation,
            Guid.NewGuid().ToString("N"),
            new TenantClaim(tenantId, "retrieval", operation, "cluster-a", DateTimeOffset.UtcNow.AddSeconds(30), "nonce", "sig"),
            JsonSerializer.SerializeToUtf8Bytes(payload));
}
