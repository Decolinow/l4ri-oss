using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Grpc.Protos;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Lari.AI.Distribution.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Integration;

/// <summary>
/// Phase 1.3 (the distribution contract): real gRPC
/// round trip for the module-plane-hosted <c>ModuleInvocation</c> service,
/// including claim-verification rejection paths (§5.2).
/// </summary>
public sealed class ModuleInvocationEndToEndTests : IAsyncLifetime
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";

    private WebApplication _app = null!;
    private GrpcChannelConnection _channel = null!;
    private ModuleInvocation.ModuleInvocationClient _client = null!;
    private TenantClaimSigner _signer = null!;

    public async ValueTask InitializeAsync()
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

        _app = builder.Build();
        _app.MapDistributionModuleWorker();

        var registry = _app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>();
        registry.Register(new FakeModuleInvocationHandler("retrieval"));

        await _app.StartAsync();

        var testServer = _app.GetTestServer();
        _channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = testServer.CreateHandler(),
        });
        _client = new ModuleInvocation.ModuleInvocationClient(_channel);
        _signer = new TenantClaimSigner();
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Invoke_WithAValidClaim_DispatchesToTheRegisteredHandler()
    {
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var response = await _client.InvokeAsync(
            request, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Equal("HELLO WORLD", response.Payload.ToStringUtf8());
    }

    [Fact]
    public async Task InvokeStream_WithAValidClaim_StreamsChunksFromTheHandler()
    {
        var request = CreateRequest("alpha beta gamma", "tenant-a", "retrieval", "search");

        using var call = _client.InvokeStream(request, cancellationToken: TestContext.Current.CancellationToken);

        var chunks = new List<DistInvokeChunk>();
        await foreach (var chunk in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(3, chunks.Count);
        Assert.Equal("ALPHA", chunks[0].Payload.ToStringUtf8(), ignoreCase: true);
        Assert.False(chunks[0].IsFinal);
        Assert.True(chunks[2].IsFinal);
    }

    [Fact]
    public async Task Invoke_WithAnExpiredClaim_IsRejectedAsUnauthenticated()
    {
        var expiredSigner = new TenantClaimSigner(TimeSpan.FromSeconds(-1));
        var request = CreateRequest("hello", "tenant-a", "retrieval", "search", expiredSigner);

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithATamperedClaim_IsRejectedAsUnauthenticated()
    {
        var request = CreateRequest("hello", "tenant-a", "retrieval", "search");
        request.Claim.TenantId = "tenant-b";

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WhenTheOuterTenantDoesNotMatchTheClaimsTenant_IsRejectedAsUnauthenticated()
    {
        // Claim is validly signed for tenant-a, but the outer request claims tenant-b.
        var request = CreateRequest("hello", "tenant-a", "retrieval", "search");
        request.TenantId = "tenant-b";

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithAClaimForAnotherCapability_IsRejectedAsUnauthenticated()
    {
        // The worker serves "retrieval" only; a validly signed claim for "memory" is not bound to it.
        var request = CreateRequest("hello", "tenant-a", "memory", "rank");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithAClaimForAnotherTargetSharingTheToken_IsRejectedAsUnauthenticated()
    {
        // The claim verifies (same ServiceToken) but names cluster-b; this worker is cluster-a.
        var request = CreateRequest("hello", "tenant-a", "retrieval", "search", claimTargetName: "cluster-b");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithAClaimWithoutATargetName_IsRejectedAsUnauthenticated()
    {
        var request = CreateRequest("hello", "tenant-a", "retrieval", "search");
        request.Claim.TargetName = string.Empty;

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_OversizedPayload_RejectedAtTransportLevel()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
            ["Modules:distribution-control-plane:ServiceToken"] = ServiceToken,
            ["Modules:distribution-grpc:MaxReceiveMessageSize"] = "1024",
        });
        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        await using var app = builder.Build();
        app.MapDistributionModuleWorker();
        app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new FakeModuleInvocationHandler("retrieval"));
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = app.GetTestServer().CreateHandler(),
        });
        var client = new ModuleInvocation.ModuleInvocationClient(channel);

        var request = CreateRequest(new string('x', 4096), "tenant-a", "retrieval", "search");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.ResourceExhausted, exception.StatusCode);
    }

    private DistInvokeRequest CreateRequest(
        string payload, string tenantId, string capability, string operation, TenantClaimSigner? signer = null,
        string claimTargetName = "cluster-a")
    {
        var claim = (signer ?? _signer).Sign(tenantId, capability, operation, claimTargetName, ServiceToken);
        return new DistInvokeRequest
        {
            TenantId = tenantId,
            Capability = capability,
            Operation = operation,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Payload = ByteString.CopyFrom(Encoding.UTF8.GetBytes(payload)),
            Claim = new DistTenantClaim
            {
                TenantId = claim.TenantId,
                Capability = claim.Capability,
                Operation = claim.Operation,
                TargetName = claim.TargetName,
                ExpiresAt = claim.ExpiresAt.ToString("O"),
                Nonce = claim.Nonce,
                Signature = claim.Signature,
            },
        };
    }
}
