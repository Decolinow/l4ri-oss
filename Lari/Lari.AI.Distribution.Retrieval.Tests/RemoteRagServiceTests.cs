using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Distribution.Retrieval.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Retrieval.Tests;

/// <summary>
/// Phase 2.2 (the distribution contract): the
/// control-plane side <see cref="RemoteRagService"/> — target resolution,
/// claim signing, dispatch, and response mapping — exercised over a
/// loopback client directly against the real
/// <see cref="RetrievalInvocationHandler"/> so the request/response
/// mapping is proven end to end without a network.
/// </summary>
public sealed class RemoteRagServiceTests
{
    private const string TenantId = "tenant-a";
    private const string ServiceToken = "cluster-a-token";

    [Fact]
    public async Task SearchAsync_WithNoExplicitBinding_DispatchesToTheDefaultTarget()
    {
        var (service, ragService, catalog, _, client) = CreateHarness();
        ragService.ResultsToReturn = [new RagQueryResult("hello world", 0.9, new Dictionary<string, object>())];

        var results = await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal("hello world", results[0].Content);
        Assert.Equal(("coll", "hello", null, 5), ragService.LastSearch);
        Assert.Single(client.Requests);
        Assert.Equal("cluster-a", catalog.GetDefault("retrieval")!.Name);
    }

    [Fact]
    public async Task SearchAsync_WithAFilter_PassesItThroughToTheWorker()
    {
        var (service, ragService, _, _, _) = CreateHarness();
        var filter = new Dictionary<string, object> { ["category"] = "docs" };

        await service.SearchAsync("coll", "hello", filter, 5, TestContext.Current.CancellationToken);

        Assert.NotNull(ragService.LastSearch!.Value.Filter);
    }

    [Fact]
    public async Task SearchAsync_WithAnExplicitBinding_DispatchesToTheBoundTarget()
    {
        var (service, ragService, catalog, bindingStore, client) = CreateHarness();
        catalog.Register(new DistributionTarget(
            "cluster-b", "retrieval", new Uri("https://rag-worker-b:5443"),
            DistributionAuthMode.ServiceToken, "cluster-b-token", IsDefault: false, TimeSpan.FromSeconds(30)));
        await bindingStore.UpsertAsync(
            new DistributionTenantBinding(TenantId, "retrieval", "cluster-b", DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);

        // The loopback client ignores which target it was called with (it always
        // calls the same handler), but the claim it captures proves which
        // ServiceToken RemoteRagService actually resolved and signed with.
        await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        var claim = client.Requests.Single().Claim;
        Assert.True((await new TenantClaimSigner().VerifyAsync(claim, "cluster-b-token", TestContext.Current.CancellationToken)).IsValid);
        Assert.False((await new TenantClaimSigner().VerifyAsync(claim, ServiceToken, TestContext.Current.CancellationToken)).IsValid);
        Assert.Empty(ragService.Ingested); // sanity: search doesn't touch ingest path
    }

    [Fact]
    public async Task IngestAsync_SerializesDocumentsAndDispatchesToTheWorker()
    {
        var (service, ragService, _, _, _) = CreateHarness();
        var documents = new[] { new RagDocument("doc-1", "content one") };

        await service.IngestAsync("coll", documents, TestContext.Current.CancellationToken);

        var ingested = Assert.Single(ragService.Ingested);
        Assert.Equal("doc-1", ingested.Id);
        Assert.Equal("content one", ingested.Content);
    }

    [Fact]
    public async Task IngestAsync_IsDispatchedAsANonIdempotentWrite()
    {
        // Ingest mutates the worker's collection: a transport retry after the
        // worker committed would duplicate documents, so it must not be marked idempotent.
        var (service, _, _, _, client) = CreateHarness();

        await service.IngestAsync(
            "coll", [new RagDocument("doc-1", "content one")], TestContext.Current.CancellationToken);

        var request = Assert.Single(client.Requests);
        Assert.Equal("ingest", request.Operation);
        Assert.False(request.IsIdempotent);
    }

    [Fact]
    public async Task SearchAsync_IsDispatchedAsAnIdempotentRead()
    {
        var (service, _, _, _, client) = CreateHarness();

        await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        var request = Assert.Single(client.Requests);
        Assert.Equal("search", request.Operation);
        Assert.True(request.IsIdempotent);
    }

    [Fact]
    public async Task SearchAsync_WhenNoTargetIsConfiguredAtAll_ThrowsDistributionTargetNotFoundException()
    {
        var catalog = new InMemoryDistributionTargetCatalog(); // no targets registered
        var bindingStore = new InMemoryDistributionTenantBindingStore();
        var ragService = new FakeRagService();
        var handler = new RetrievalInvocationHandler(ragService);
        var client = new LoopbackModuleInvocationClient(handler);
        var service = new RemoteRagService(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);

        await Assert.ThrowsAsync<DistributionTargetNotFoundException>(async () =>
            await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SearchAsync_WhenTheWorkerReturnsAFailure_ThrowsDistributionExceptionWithTheErrorDetails()
    {
        var (service, ragService, _, _, _) = CreateHarness();
        ragService.ThrowOnSearch = new InvalidOperationException("vector store unreachable");

        var ex = await Assert.ThrowsAsync<DistributionException>(async () =>
            await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken));

        Assert.Contains("vector store unreachable", ex.Message);
    }

    private static (
        RemoteRagService Service,
        FakeRagService RagService,
        InMemoryDistributionTargetCatalog Catalog,
        InMemoryDistributionTenantBindingStore BindingStore,
        LoopbackModuleInvocationClient Client) CreateHarness()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            "cluster-a", "retrieval", new Uri("https://rag-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var bindingStore = new InMemoryDistributionTenantBindingStore();
        var ragService = new FakeRagService();
        var handler = new RetrievalInvocationHandler(ragService);
        var client = new LoopbackModuleInvocationClient(handler);
        var service = new RemoteRagService(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);

        return (service, ragService, catalog, bindingStore, client);
    }
}
