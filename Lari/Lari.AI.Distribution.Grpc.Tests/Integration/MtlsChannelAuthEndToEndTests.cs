using System.Security.Cryptography.X509Certificates;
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
/// Phase 4.1 (the distribution contract): mTLS channel
/// auth on the module-plane <c>ModuleInvocation</c> service. With
/// <c>Modules:distribution-grpc:RequireClientCertificate</c> enabled, an
/// inbound call without a trusted client certificate (the real TLS handshake
/// or the mesh-forwarded <c>X-Forwarded-Client-Cert</c> header) is rejected
/// as <see cref="StatusCode.Unauthenticated"/> before any handler runs.
/// </summary>
public sealed class MtlsChannelAuthEndToEndTests : IAsyncLifetime
{
    private const string ServiceToken = "shared-service-token-0123456789abcdef";

    private WebApplication _app = null!;
    private GrpcChannelConnection _channel = null!;
    private ModuleInvocation.ModuleInvocationClient _client = null!;
    private TenantClaimSigner _signer = null!;
    private X509Certificate2 _allowedClientCertificate = null!;

    public async ValueTask InitializeAsync()
    {
        _allowedClientCertificate = TestCertificates.CreateSelfSigned("distribution-allowed-client");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:distribution-control-plane:Endpoint"] = "https://control-plane:5443",
            ["Modules:distribution-control-plane:Capability"] = "retrieval",
            ["Modules:distribution-control-plane:TargetName"] = "cluster-a",
            ["Modules:distribution-control-plane:ServiceToken"] = ServiceToken,
            ["Modules:distribution-grpc:RequireClientCertificate"] = "true",
            ["Modules:distribution-grpc:AllowedClientCertificateThumbprints"] = _allowedClientCertificate.Thumbprint,
            ["Modules:distribution-grpc:TrustedProxyAddresses"] = "10.1.2.3, 10.9.0.0/16",
        });

        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        _app = builder.Build();
        // TestServer has no socket peer: simulate the direct peer address from a test-only header.
        _app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue("x-test-peer", out var peer)
                && System.Net.IPAddress.TryParse(peer.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }

            return next();
        });
        _app.MapDistributionModuleWorker();

        _app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new FakeModuleInvocationHandler("retrieval"));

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
        _allowedClientCertificate?.Dispose();
    }

    [Fact]
    public async Task Invoke_WithoutAClientCertificate_IsRejectedAsUnauthenticated()
    {
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithANonAllowlistedClientCertificate_IsRejectedAsUnauthenticated()
    {
        using var foreignCertificate = TestCertificates.CreateSelfSigned("distribution-foreign-client");
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(
                request, CreateMtlsMetadata(foreignCertificate, "10.1.2.3"), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithTheAllowlistedClientCertificate_DispatchesToTheHandler()
    {
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var response = await _client.InvokeAsync(
            request, CreateMtlsMetadata(_allowedClientCertificate, "10.1.2.3"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        Assert.Equal("HELLO WORLD", response.Payload.ToStringUtf8());
    }

    [Fact]
    public async Task Invoke_WithForwardedCertificateFromAnUntrustedPeer_IsRejectedAsUnauthenticated()
    {
        // A valid allowlisted certificate in the header, but sent directly by a
        // peer that is not a configured trusted proxy: a spoofed identity.
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(
                request, CreateMtlsMetadata(_allowedClientCertificate, "203.0.113.9"),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithForwardedCertificateAndNoKnownPeerAddress_IsRejectedAsUnauthenticated()
    {
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(
                request, CreateMtlsMetadata(_allowedClientCertificate, peer: null),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithForwardedCertificateFromAPeerInATrustedCidr_DispatchesToTheHandler()
    {
        var request = CreateRequest("hello world", "tenant-a", "retrieval", "search");

        var response = await _client.InvokeAsync(
            request, CreateMtlsMetadata(_allowedClientCertificate, "10.9.44.7"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
    }

    private static Metadata CreateMtlsMetadata(X509Certificate2 certificate, string? peer)
    {
        var metadata = new Metadata { { "x-forwarded-client-cert", Convert.ToBase64String(certificate.RawData) } };
        if (peer is not null)
        {
            metadata.Add("x-test-peer", peer);
        }

        return metadata;
    }

    private DistInvokeRequest CreateRequest(
        string payload, string tenantId, string capability, string operation)
    {
        var claim = _signer.Sign(tenantId, capability, operation, "cluster-a", ServiceToken);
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
