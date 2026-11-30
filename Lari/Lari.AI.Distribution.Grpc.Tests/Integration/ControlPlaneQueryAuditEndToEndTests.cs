using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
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
/// Phase 4.2 (the distribution contract): every
/// <c>QueryControlPlane</c> call on the control-plane side is recorded
/// through <see cref="ISecurityAuditStore"/> — a dispatched call as a
/// success event, a rejected cross-tenant attempt as a security event, both
/// carrying <c>TargetName</c> + <c>TenantId</c> in the detail tag.
/// </summary>
public sealed class ControlPlaneQueryAuditEndToEndTests : IAsyncLifetime
{
    private const string ClusterAToken = "cluster-a-token-0123456789abcdefghij";
    private const string ClusterBToken = "cluster-b-token-0123456789abcdefghij";

    private readonly RecordingSecurityAuditStore _auditStore = new();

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

        builder.Services.AddSingleton<ISecurityAuditStore>(_auditStore);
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
    public async Task Query_DispatchedCall_RecordsControlPlaneQuerySucceededAuditEntry()
    {
        var request = CreateRequest("tenant-a", "cluster-a", ClusterAToken, "resolve-rag-policy");

        await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(_auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ControlPlaneQuerySucceeded, entry.Action);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Equal("dist:cluster-a", entry.Identifier);
        Assert.Contains("TargetName=cluster-a", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("TenantId", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("Outcome=Succeeded", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Query_RejectedCrossTenantAttempt_RecordsControlPlaneQueryFailedAuditEntry()
    {
        // tenant-b is not bound to any target — cluster-b presents a valid
        // credential for itself, but the reverse cross-check must reject it.
        var request = CreateRequest("tenant-b", "cluster-b", ClusterBToken, "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.PermissionDenied, exception.StatusCode);

        var entry = Assert.Single(_auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ControlPlaneQueryFailed, entry.Action);
        Assert.Equal("tenant-b", entry.TenantId);
        Assert.Equal("dist:cluster-b", entry.Identifier);
        Assert.Contains("TargetName=cluster-b", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("Outcome=Failed", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("not bound", entry.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Query_InvalidClaimAttempt_RecordsControlPlaneQueryFailedAuditEntry()
    {
        // Claims to be cluster-a but signs with cluster-b's token.
        var request = CreateRequest("tenant-a", "cluster-a", ClusterBToken, "resolve-rag-policy");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.QueryAsync(request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);

        var entry = Assert.Single(_auditStore.Entries);
        Assert.Equal(SecurityAuditAction.ControlPlaneQueryFailed, entry.Action);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Contains("Outcome=Failed", entry.Detail, StringComparison.Ordinal);
        Assert.Contains("claim", entry.Detail, StringComparison.OrdinalIgnoreCase);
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
