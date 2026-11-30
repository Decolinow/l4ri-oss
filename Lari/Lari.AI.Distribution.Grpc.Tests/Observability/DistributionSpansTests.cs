using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Grpc.Net.Client;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Diagnostics;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Observability;

/// <summary>
/// Phase 4.4 (the distribution contract): every
/// <c>InvokeModule</c>/<c>QueryControlPlane</c> call emits an
/// <see cref="System.Diagnostics.Activity"/> on both sides, tagged with
/// <c>lari.distribution.target</c>, following the
/// <c>Lari.AI.Runtime.LariDiagnostics</c> conventions. These tests attach a
/// local <see cref="ActivityListener"/> (no OTel collector needed) and run
/// real loopback calls, asserting the spans exist and carry the target tag.
/// </summary>
public sealed class DistributionSpansTests
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";
    private const string ClusterAToken = "cluster-a-token-0123456789abcdefghij";

    [Fact]
    public async Task Invoke_ProducesClientAndServerSpansTaggedWithTargetName()
    {
        await using var workerApp = await StartWorkerAsync();
        var client = new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = workerApp.GetTestServer().CreateHandler(),
            }));

        // The unique operation name is the discriminator: a local
        // ActivityListener samples every span this source emits while
        // registered, including spans from test classes that run in
        // parallel — filtering on a name no other test uses keeps the
        // assertions deterministic.
        const string operation = "observe-search";
        var captured = new ConcurrentQueue<Activity>();
        using var listener = CaptureSpans(captured);

        await client.InvokeAsync(
            CreateTarget(), CreateInvokeRequest(operation), TestContext.Current.CancellationToken);

        var clientSpan = Assert.Single(
            captured.ToArray(),
            a => a.Kind == ActivityKind.Client && a.OperationName == "ModuleInvocation"
                 && a.GetTagItem("lari.distribution.operation") as string == operation);
        Assert.Equal("cluster-a", clientSpan.GetTagItem("lari.distribution.target"));
        Assert.Equal("retrieval", clientSpan.GetTagItem("lari.distribution.capability"));

        var serverSpan = Assert.Single(
            captured.ToArray(),
            a => a.Kind == ActivityKind.Server && a.OperationName == "ModuleInvocation"
                 && a.GetTagItem("lari.distribution.operation") as string == operation);
        Assert.Equal("cluster-a", serverSpan.GetTagItem("lari.distribution.target"));

        client.Dispose();
    }

    [Fact]
    public async Task InvokeStream_ProducesClientAndServerStreamSpansTaggedWithTargetName()
    {
        await using var workerApp = await StartWorkerAsync();
        var client = new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = workerApp.GetTestServer().CreateHandler(),
            }));

        const string operation = "observe-stream";
        var captured = new ConcurrentQueue<Activity>();
        using var listener = CaptureSpans(captured);

        await foreach (var _ in client.InvokeStreamAsync(
            CreateTarget(), CreateInvokeRequest(operation), TestContext.Current.CancellationToken))
        {
            // Consume the stream.
        }

        Assert.Contains(captured.ToArray(), a =>
            a.Kind == ActivityKind.Client && a.OperationName == "ModuleInvocation.Stream"
            && a.GetTagItem("lari.distribution.target") as string == "cluster-a"
            && a.GetTagItem("lari.distribution.operation") as string == operation);
        Assert.Contains(captured.ToArray(), a =>
            a.Kind == ActivityKind.Server && a.OperationName == "ModuleInvocation.Stream"
            && a.GetTagItem("lari.distribution.target") as string == "cluster-a"
            && a.GetTagItem("lari.distribution.operation") as string == operation);

        client.Dispose();
    }

    [Fact]
    public async Task Query_ProducesClientAndServerSpansTaggedWithTargetName()
    {
        await using var controlPlaneApp = await StartControlPlaneAsync();
        var queryClient = new GrpcControlPlaneQueryClient(
            Options.Create(new ModuleWorkerOptions
            {
                ControlPlaneEndpoint = new Uri("https://control-plane:5443"),
                Capability = "retrieval",
                TargetName = "cluster-a",
                ServiceToken = ClusterAToken,
            }),
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = controlPlaneApp.GetTestServer().CreateHandler(),
            }));

        const string queryName = "observe-resolve";
        var captured = new ConcurrentQueue<Activity>();
        using var listener = CaptureSpans(captured);

        var signer = new TenantClaimSigner();
        var claim = signer.Sign("tenant-a", "retrieval", queryName, "cluster-a", ClusterAToken);
        var request = new ControlPlaneQueryRequest(
            TenantId: "tenant-a",
            Capability: "retrieval",
            TargetName: "cluster-a",
            QueryName: queryName,
            Claim: claim,
            Parameters: new Dictionary<string, string>());

        await queryClient.QueryAsync(request, TestContext.Current.CancellationToken);

        var clientSpan = Assert.Single(
            captured.ToArray(),
            a => a.Kind == ActivityKind.Client && a.OperationName == "ControlPlaneQuery"
                 && a.GetTagItem("lari.distribution.query") as string == queryName);
        Assert.Equal("cluster-a", clientSpan.GetTagItem("lari.distribution.target"));

        var serverSpan = Assert.Single(
            captured.ToArray(),
            a => a.Kind == ActivityKind.Server && a.OperationName == "ControlPlaneQuery"
                 && a.GetTagItem("lari.distribution.query") as string == queryName);
        Assert.Equal("cluster-a", serverSpan.GetTagItem("lari.distribution.target"));

        queryClient.Dispose();
    }

    private static ActivityListener CaptureSpans(ConcurrentQueue<Activity> captured)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DistributionDiagnostics.ServiceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => captured.Enqueue(activity),
        };

        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static async Task<WebApplication> StartWorkerAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
            ["Modules:distribution-control-plane:ServiceToken"] = ServiceToken,
        });

        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        var app = builder.Build();
        app.MapDistributionModuleWorker();
        app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new FakeModuleInvocationHandler("retrieval"));

        await app.StartAsync();
        return app;
    }

    private static async Task<WebApplication> StartControlPlaneAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-target-retrieval-cluster-a:Endpoint"] = "https://rag-worker-a:5443",
            ["Modules:distribution-target-retrieval-cluster-a:ServiceToken"] = ClusterAToken,
            ["Modules:distribution-target-retrieval-cluster-a:IsDefault"] = "true",
        });

        builder.Services.AddDistributionControlPlane(builder.Configuration, "retrieval");

        var app = builder.Build();
        app.MapDistributionControlPlane();
        app.Services.GetRequiredService<IControlPlaneQueryHandlerRegistry>()
            .Register(new FakeControlPlaneQueryHandler("retrieval"));
        await app.Services.GetRequiredService<IDistributionTenantBindingStore>().UpsertAsync(
            new DistributionTenantBinding("tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "test"));

        await app.StartAsync();
        return app;
    }

    private static DistributionTarget CreateTarget()
        => new(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.ServiceToken,
            ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30));

    private static ModuleInvocationRequest CreateInvokeRequest(string operation)
    {
        var claim = new TenantClaimSigner().Sign("tenant-a", "retrieval", operation, "cluster-a", ServiceToken);
        return new ModuleInvocationRequest(
            TenantId: "tenant-a",
            Capability: "retrieval",
            Operation: operation,
            CorrelationId: Guid.NewGuid().ToString("N"),
            Claim: claim,
            Payload: Encoding.UTF8.GetBytes("hello"));
    }
}
