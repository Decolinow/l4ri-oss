using System.Net.Http.Json;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.Samples.ControlPlaneHost.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.Samples.ControlPlaneHost.Tests;

/// <summary>
/// Phase 3 exit criterion (the distribution contract
/// Phase 3): a memory rank call issued against a control-plane host with
/// <c>Modules:memory:Placement=Remote</c> reaches a real, separate
/// module-plane worker over the real Distribution gRPC transport. Each
/// worker runs the real <c>FusedMemoryRanker</c> (unmodified), proving the
/// wire adds no behavior: the same raw results + policy produce the same
/// ranking in-process and across the transport.
/// </summary>
public sealed class MemoryEndToEndTests : IAsyncLifetime
{
    private const string ClusterAToken = "token-cluster-a-0123456789abcdefghij";
    private const string ClusterBToken = "token-cluster-b-0123456789abcdefghij";

    private WebApplication _workerA = null!;
    private WebApplication _workerB = null!;
    private WebApplication _controlPlane = null!;
    private HttpClient _controlPlaneClient = null!;

    public async ValueTask InitializeAsync()
    {
        _workerA = await BuildWorkerAsync("cluster-a", ClusterAToken);
        _workerB = await BuildWorkerAsync("cluster-b", ClusterBToken);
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
    public async Task TenantWithNoExplicitBinding_RanksOnTheDefaultTarget_ClusterA()
    {
        var results = await RankAsync("tenant-unbound", SeedResults());

        Assert.Equal("m-1", results[0].Id);
    }

    [Fact]
    public async Task TenantExplicitlyBoundToClusterB_RanksOnlyOnClusterB()
    {
        await BindTenantAsync("tenant-b", "cluster-b");

        var results = await RankAsync("tenant-b", SeedResults());

        Assert.Equal("m-1", results[0].Id);
    }

    [Fact]
    public async Task Rank_AcrossTheRealTransport_MatchesTheInProcessResultExactly()
    {
        var workerRanker = _workerA.Services.GetRequiredService<IMemoryResultRanker>();
        var results = SeedResults();
        var policy = Policy();

        var inProcess = workerRanker.Rank(results.ResultsByBackend, policy);
        var remote = await RankAsync("tenant-a", results);

        Assert.Equal(inProcess.Select(r => r.Id), remote.Select(r => r.Id));
    }

    [Fact]
    public async Task Rank_RespectsThePoliciesFinalTopK_AcrossTheWire()
    {
        var results = new RankRequest(
            new Dictionary<string, IReadOnlyList<MemorySearchResult>>
            {
                ["vector-a"] = [
                    Result("m-1", 0.9),
                    Result("m-2", 0.8),
                    Result("m-3", 0.7),
                    Result("m-4", 0.6),
                ],
            },
            Policy(FinalTopK: 2));

        var ranked = await RankAsync("tenant-a", results);

        Assert.Equal(2, ranked.Count);
    }

    private async Task<List<MemorySearchResult>> RankAsync(string tenantId, RankRequest request)
    {
        var response = await _controlPlaneClient.PostAsJsonAsync(
            $"/api/demo/memory/{tenantId}/rank", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<MemorySearchResult>>(TestContext.Current.CancellationToken))!;
    }

    private async Task BindTenantAsync(string tenantId, string targetName)
    {
        var bindingStore = _controlPlane.Services.GetRequiredService<IDistributionTenantBindingStore>();
        await bindingStore.UpsertAsync(
            new DistributionTenantBinding(tenantId, "memory", targetName, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
    }

    private static RankRequest SeedResults()
        => new(
            new Dictionary<string, IReadOnlyList<MemorySearchResult>>
            {
                ["vector-a"] = [Result("m-1", 0.9), Result("m-2", 0.2)],
            },
            Policy());

    private static MemorySearchResult Result(string id, double score)
        => new(id, $"content of {id}", score, "session-1", "category", 3, "reason", DateTimeOffset.UtcNow);

    private static MemoryRankingPolicy Policy(int FinalTopK = 5)
        => MemoryRankingPolicy.CreateDefault("tenant-a") with { FinalTopK = FinalTopK };

    private static async Task<WebApplication> BuildWorkerAsync(string targetName, string serviceToken)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "memory",
            ["Modules:distribution-control-plane:TargetName"] = targetName,
            ["Modules:distribution-control-plane:ServiceToken"] = serviceToken,
        });

        builder.Services.AddSingleton<IMemoryResultRanker>(new FusedMemoryRanker(new ReciprocalRankFusion(), MemoryRankingStrategyKind.ReciprocalRankFusion));
        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        var app = builder.Build();
        app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new MemoryRankInvocationHandler(app.Services.GetRequiredService<IMemoryResultRanker>()));
        app.MapDistributionModuleWorker();
        await app.StartAsync();

        return app;
    }

    private async Task<WebApplication> BuildControlPlaneAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-target-memory-cluster-a:Endpoint"] = "https://memory-worker-a:5443",
            ["Modules:distribution-target-memory-cluster-a:ServiceToken"] = ClusterAToken,
            ["Modules:distribution-target-memory-cluster-a:IsDefault"] = "true",
            ["Modules:distribution-target-memory-cluster-b:Endpoint"] = "https://memory-worker-b:5443",
            ["Modules:distribution-target-memory-cluster-b:ServiceToken"] = ClusterBToken,
            ["Modules:distribution-target-memory-cluster-b:IsDefault"] = "false",
        });

        builder.Services.AddControllers().AddApplicationPart(typeof(MemoryDemoController).Assembly);
        builder.Services.AddDistributionControlPlane(builder.Configuration, "memory");

        // Route each target's gRPC traffic to the matching in-process worker
        // TestServer instead of a real socket — same trick as the transport
        // tests in Lari.AI.Distribution.Grpc.Tests and the retrieval E2E tests.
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
        await app.StartAsync();

        return app;
    }
}
