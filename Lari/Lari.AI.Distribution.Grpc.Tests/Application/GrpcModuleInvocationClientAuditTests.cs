using System.Net;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

/// <summary>
/// Phase 4.2 (the distribution contract): the
/// control-plane side records every outbound <c>InvokeModule</c> call
/// through <see cref="ISecurityAuditStore"/> — a dispatched call as a
/// success event, a transport failure as a security event.
/// </summary>
public sealed class GrpcModuleInvocationClientAuditTests
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";

    [Fact]
    public async Task InvokeAsync_SuccessfulDispatch_RecordsModuleInvocationSucceededAuditEntry()
    {
        var auditStore = new RecordingSecurityAuditStore();
        await using var workerApp = await StartWorkerAsync();

        var client = new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = workerApp.GetTestServer().CreateHandler(),
            }),
            auditStores: [auditStore]);
        var target = new DistributionTarget(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.ServiceToken,
            ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30));

        var response = await client.InvokeAsync(target, CreateRequest(), TestContext.Current.CancellationToken);

        Assert.True(response.Success);

        var entry = Assert.Single(auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ModuleInvocationSucceeded, entry.Action);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Equal("dist:cluster-a", entry.Identifier);
        Assert.Contains("TargetName=cluster-a", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("Outcome=Succeeded", entry.Detail, StringComparison.Ordinal);

        client.Dispose();
    }

    [Fact]
    public async Task InvokeAsync_TransportFailure_RecordsModuleInvocationFailedAuditEntry()
    {
        var auditStore = new RecordingSecurityAuditStore();
        var client = new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new UnavailableHttpHandler(),
            }),
            auditStores: [auditStore]);
        var target = new DistributionTarget(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.ServiceToken,
            ServiceToken, IsDefault: true, TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(target, CreateRequest(), TestContext.Current.CancellationToken));

        var entry = Assert.Single(auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ModuleInvocationFailed, entry.Action);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Contains("TargetName=cluster-a", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("Outcome=Failed", entry.Detail, StringComparison.Ordinal);

        client.Dispose();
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

    private static ModuleInvocationRequest CreateRequest()
    {
        var claim = new TenantClaimSigner().Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        return new ModuleInvocationRequest(
            TenantId: "tenant-a",
            Capability: "retrieval",
            Operation: "search",
            CorrelationId: Guid.NewGuid().ToString("N"),
            Claim: claim,
            Payload: Encoding.UTF8.GetBytes("hello"));
    }

    private sealed class UnavailableHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
