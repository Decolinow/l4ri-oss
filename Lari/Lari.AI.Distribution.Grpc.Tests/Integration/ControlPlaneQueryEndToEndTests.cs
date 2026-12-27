using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Domain;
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
/// round trip for the control-plane-hosted <c>ControlPlaneQuery</c>
/// service, including the layer-2 claim check and the reverse
/// tenant/target cross-check (§3.2/§5.2).
/// </summary>
public sealed class ControlPlaneQueryEndToEndTests : IAsyncLifetime
{
    private const string ClusterAToken = "cluster-a-token-0123456789abcdefghij";
    private const string ClusterBToken = "cluster-b-token-0123456789abcdefghij";

    private WebApplication _app = null!;
    private GrpcChannelConnection _channel = null!;
    private ControlPlaneQuery.ControlPlaneQueryClient _client = null!;
    private TenantClaimSigner _signer = null!;

    public async ValueTask InitializeAsync()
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

        builder.Services.AddDistributionControlPlane(builder.Configuration, "retrieval");

        _app = builder.Build();
        _app.MapDistributionControlPlane();

        _app.Services.GetRequiredService<IControlPlaneQueryHandlerRegistry>()
            .Register(new FakeControlPlaneQueryHandler("retrieval"));

        var bindingStore = _app.Services.GetRequiredService<IDistributionTenantBindingStore>();
        await bindingStore.UpsertAsync(new DistributionTenantBinding(
            "tenant-a", "retrieval", "cluster-a", DateTimeOffset.UtcNow, "test"));

        await _app.StartAsync();

        var testServer = _app.GetTestServer();
        _channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = testServer.CreateHandler(),
        });
        _client = new ControlPlaneQuery.ControlPlaneQueryClient(_channel);
        _signer = new TenantClaimSigner();
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Query_FromABoundTenantOnItsOwnTarget_DispatchesToTheHandler()
    {
        var request = CreateRequest("tenant-a", "cluster-a", ClusterAToken, "resolve-rag-policy");

        var response = await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Equal("resolve-rag-policy", response.Payload.ToStringUtf8());
    }

    [Fact]
    public async Task Query_FromAnUnknownTarget_IsRejectedAsPermissionDenied()
    {
        var request = CreateRequest("tenant-a", "cluster-c", "irrelevant-token", "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.PermissionDenied, exception.StatusCode);
    }

    [Fact]
    public async Task Query_SignedWithTheWrongTargetsToken_IsRejectedAsUnauthenticated()
    {
        // Claims to be cluster-a but signs with cluster-b's token.
        var request = CreateRequest("tenant-a", "cluster-a", ClusterBToken, "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Query_WhenTheOuterQueryNameDoesNotMatchTheClaimsOperation_IsRejectedAsUnauthenticated()
    {
        // Claim is validly signed for "resolve-rag-policy", but the outer
        // request asks a different question.
        var request = CreateRequest("tenant-a", "cluster-a", ClusterAToken, "resolve-rag-policy");
        request.QueryName = "list-enabled-collections";

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Query_WithAClaimNamingAnotherTarget_IsRejectedEvenWithTheCorrectToken()
    {
        // Signed with cluster-a's token (so the signature verifies) but the claim names cluster-b.
        var request = CreateRequest("tenant-a", "cluster-a", ClusterAToken, "resolve-rag-policy", claimTargetName: "cluster-b");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Query_WithAClaimWithoutATargetName_IsRejectedAsUnauthenticated()
    {
        var request = CreateRequest("tenant-a", "cluster-a", ClusterAToken, "resolve-rag-policy");
        request.Claim.TargetName = string.Empty;

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Query_ForATenantNotBoundToTheCallingTarget_IsRejectedAsPermissionDenied()
    {
        // tenant-b is not bound to any target — cluster-b presents a
        // perfectly valid credential for itself, but must not be able to
        // ask about a tenant it doesn't serve.
        var request = CreateRequest("tenant-b", "cluster-b", ClusterBToken, "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.PermissionDenied, exception.StatusCode);
    }

    [Fact]
    public async Task Query_FromTheDefaultTarget_ForATenantWithNoBinding_IsAllowed()
    {
        var request = CreateRequest("tenant-unbound", "cluster-a", ClusterAToken, "resolve-rag-policy");

        var response = await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
    }

    [Fact]
    public async Task Query_FromTheDefaultTarget_ForATenantBoundToAnotherTarget_IsRejectedAsPermissionDenied()
    {
        await _app.Services.GetRequiredService<IDistributionTenantBindingStore>().UpsertAsync(
            new DistributionTenantBinding("tenant-elsewhere", "retrieval", "cluster-b", DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
        var request = CreateRequest("tenant-elsewhere", "cluster-a", ClusterAToken, "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.PermissionDenied, exception.StatusCode);
    }

    private DistQueryRequest CreateRequest(
        string tenantId, string targetName, string serviceToken, string queryName, string? claimTargetName = null)
    {
        var claim = _signer.Sign(tenantId, "retrieval", queryName, claimTargetName ?? targetName, serviceToken);
        return new DistQueryRequest
        {
            TenantId = tenantId,
            Capability = "retrieval",
            TargetName = targetName,
            QueryName = queryName,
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
