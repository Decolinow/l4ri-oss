using System.Net.Http.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.Samples.ControlPlaneHost.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.Samples.ControlPlaneHost.Tests;

/// <summary>
/// Phase 2 exit criterion (the distribution contract
/// Phase 2): a RAG search issued against a control-plane host with
/// <c>Modules:retrieval:Placement=Remote</c> reaches a real, separate
/// module-plane worker over the real Distribution gRPC transport, and two
/// tenants bound to different targets are routed to — and only to — their
/// own worker. Each worker runs the real <c>DefaultRagService</c>
/// (unmodified) against its own <see cref="InMemoryVectorStore"/>, proving
/// content isolation, not just "a call was made".
/// </summary>
public sealed class RetrievalEndToEndTests : IAsyncLifetime
{
    private const string ClusterAToken = "token-cluster-a-0123456789abcdefghij";
    private const string ClusterBToken = "token-cluster-b-0123456789abcdefghij";

    private WebApplication _workerA = null!;
    private WebApplication _workerB = null!;
    private WebApplication _controlPlane = null!;
    private HttpClient _controlPlaneClient = null!;

    public async ValueTask InitializeAsync()
    {
        _workerA = await BuildWorkerAsync(() => _controlPlane, "cluster-a", ClusterAToken, seedContent: "content from cluster A");
        _workerB = await BuildWorkerAsync(() => _controlPlane, "cluster-b", ClusterBToken, seedContent: "content from cluster B");
        _controlPlane = await BuildControlPlaneAsync();
        _controlPlaneClient = _controlPlane.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _controlPlaneClient.Dispose();
        await _controlPlane.DisposeAsync();
        await _workerA.DisposeAsync();
        await _workerB.DisposeAsync();
    }

    [Fact]
    public async Task TenantWithNoExplicitBinding_SearchesTheDefaultTarget_ClusterA()
    {
        var results = await SearchAsync("tenant-unbound");

        var result = Assert.Single(results);
        Assert.Equal("content from cluster A", result.Content);
    }

    [Fact]
    public async Task TenantExplicitlyBoundToClusterB_SearchesOnlyClusterB()
    {
        await BindTenantAsync("tenant-b", "cluster-b");

        var results = await SearchAsync("tenant-b");

        var result = Assert.Single(results);
        Assert.Equal("content from cluster B", result.Content);
    }

    [Fact]
    public async Task TwoTenants_RouteToDifferentWorkers_Independently_InTheSameProcessLifetime()
    {
        await BindTenantAsync("tenant-x", "cluster-a");
        await BindTenantAsync("tenant-y", "cluster-b");

        var resultsX = await SearchAsync("tenant-x");
        var resultsY = await SearchAsync("tenant-y");

        Assert.Equal("content from cluster A", Assert.Single(resultsX).Content);
        Assert.Equal("content from cluster B", Assert.Single(resultsY).Content);
    }

    [Fact]
    public async Task Ingest_ThenSearch_RoundTripsThroughTheRemoteWorker()
    {
        await BindTenantAsync("tenant-ingest", "cluster-a");

        var ingestResponse = await _controlPlaneClient.PostAsJsonAsync(
            "/api/demo/retrieval/tenant-ingest/ingest",
            new IngestRequest("fresh-docs", [new RagDocument("doc-new", "brand new ingested content")]),
            TestContext.Current.CancellationToken);
        ingestResponse.EnsureSuccessStatusCode();

        var searchResponse = await _controlPlaneClient.PostAsJsonAsync(
            "/api/demo/retrieval/tenant-ingest/search",
            new SearchRequest("fresh-docs", "anything", 5),
            TestContext.Current.CancellationToken);
        searchResponse.EnsureSuccessStatusCode();
        var results = await searchResponse.Content.ReadFromJsonAsync<List<RagQueryResult>>(TestContext.Current.CancellationToken);

        Assert.Contains(results!, r => r.Content == "brand new ingested content");
    }

    [Fact]
    public async Task Search_OfACollectionTheTenantDoesNotOwn_IsRefusedByTheWorker()
    {
        // The test server hands the control plane's unhandled exception to the caller.
        var refusal = await Assert.ThrowsAsync<DistributionException>(() => SearchAsync("tenant-intruder"));

        Assert.Equal(RetrievalInvocationHandler.CollectionNotFoundCode, refusal.ErrorCode);
    }

    private async Task<List<RagQueryResult>> SearchAsync(string tenantId)
    {
        var response = await _controlPlaneClient.PostAsJsonAsync(
            $"/api/demo/retrieval/{tenantId}/search",
            new SearchRequest("docs", "anything", 5),
            TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<RagQueryResult>>(TestContext.Current.CancellationToken))!;
    }

    private async Task BindTenantAsync(string tenantId, string targetName)
    {
        var bindingStore = _controlPlane.Services.GetRequiredService<IDistributionTenantBindingStore>();
        await bindingStore.UpsertAsync(
            new DistributionTenantBinding(tenantId, "retrieval", targetName, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
    }

    private static async Task<WebApplication> BuildWorkerAsync(
        Func<WebApplication> controlPlane, string targetName, string serviceToken, string seedContent)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = targetName,
            ["Modules:distribution-control-plane:ServiceToken"] = serviceToken,
        });

        var vectorStore = new InMemoryVectorStore();
        builder.Services.AddSingleton<IVectorStore>(vectorStore);
        builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new StubEmbeddingGenerator());
        builder.Services.AddSingleton<IRagService, DefaultRagService>();
        builder.Services.AddDistributionModuleWorker(builder.Configuration);
        // The worker's ownership check calls back into the control plane, which is built after the workers.
        builder.Services.Replace(ServiceDescriptor.Singleton<IControlPlaneQueryClient>(_ =>
            new GrpcControlPlaneQueryClient(
                Microsoft.Extensions.Options.Options.Create(
                    new ModuleWorkerOptions { ControlPlaneEndpoint = new Uri("http://localhost") }),
                _ => GrpcChannelConnection.ForAddress("http://localhost", new Grpc.Net.Client.GrpcChannelOptions
                {
                    HttpHandler = controlPlane().GetTestServer().CreateHandler(),
                }))));

        var app = builder.Build();
        var collector = new RetrievalUsageCollector();
        app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new RetrievalInvocationHandler(
                new DefaultRagServiceFactory(new StubEmbeddingGenerator(), usageTracker: collector),
                vectorStore,
                new ControlPlaneRetrievalCollectionResolver(
                    app.Services.GetRequiredService<IControlPlaneQueryClient>(),
                    app.Services.GetRequiredService<ITenantClaimSigner>(),
                    targetName,
                    serviceToken),
                collector));
        app.MapDistributionModuleWorker();
        await app.StartAsync();

        // Seed both collections used by the tests directly through the real
        // IRagService (exercises the same ingest path the demo controller uses).
        var ragService = app.Services.GetRequiredService<IRagService>();
        await ragService.IngestAsync("docs", [new RagDocument("doc-1", seedContent)]);

        return app;
    }

    private async Task<WebApplication> BuildControlPlaneAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-target-retrieval-cluster-a:Endpoint"] = "https://rag-worker-a:5443",
            ["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = ClusterAToken,
            ["Modules:distribution-target-retrieval-cluster-a:IsDefault"] = "true",
            ["Modules:distribution-target-retrieval-cluster-b:Endpoint"] = "https://rag-worker-b:5443",
            ["Modules:distribution-target-retrieval-cluster-b:ServiceToken"] = ClusterBToken,
            ["Modules:distribution-target-retrieval-cluster-b:IsDefault"] = "false",
        });

        builder.Services.AddControllers().AddApplicationPart(typeof(RetrievalDemoController).Assembly);
        builder.Services.AddDistributionControlPlane(builder.Configuration, "retrieval");
        var collections = new InMemoryRagCatalogStore();
        foreach (var (tenantId, name) in new[]
        {
            ("tenant-unbound", "docs"), ("tenant-b", "docs"), ("tenant-x", "docs"), ("tenant-y", "docs"),
            ("tenant-ingest", "fresh-docs"),
        })
        {
            await collections.UpsertCollectionAsync(new RagCollectionRecord
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = name,
                VectorStoreName = name,
                EmbeddingDimensions = 2,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        }

        // Route each target's gRPC traffic to the matching in-process worker
        // TestServer instead of a real socket — same trick as the transport
        // tests in Lari.AI.Distribution.Grpc.Tests.
        builder.Services.Replace(ServiceDescriptor.Singleton<IModuleInvocationClient>(_ =>
            new GrpcModuleInvocationClient(uri => GrpcChannelConnection.ForAddress("http://localhost", new Grpc.Net.Client.GrpcChannelOptions
            {
                HttpHandler = uri.Host.Contains("worker-a", StringComparison.Ordinal)
                    ? _workerA.GetTestServer().CreateHandler()
                    : _workerB.GetTestServer().CreateHandler(),
            }))));

        var app = builder.Build();
        app.MapControllers();
        app.MapDistributionControlPlane();
        app.Services.GetRequiredService<IControlPlaneQueryHandlerRegistry>()
            .Register(new RetrievalControlPlaneQueryHandler(new InMemoryRagPolicyStore(), collections));
        await app.StartAsync();

        return app;
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("stub");

        public void Dispose()
        {
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }
}
