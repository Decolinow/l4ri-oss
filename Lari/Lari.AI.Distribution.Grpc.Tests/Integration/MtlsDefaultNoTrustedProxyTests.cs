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
/// Default configuration (no <c>TrustedProxyAddresses</c>): the forwarded
/// client-certificate header is never honored, even from a peer that would be
/// a proxy elsewhere, while a real TLS peer certificate keeps working.
/// </summary>
public sealed class MtlsDefaultNoTrustedProxyTests : IAsyncLifetime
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
        });

        builder.Services.AddDistributionModuleWorker(builder.Configuration);

        _app = builder.Build();
        // TestServer has no socket or TLS peer: simulate both from test-only headers.
        _app.Use((context, next) =>
        {
            if (context.Request.Headers.TryGetValue("x-test-peer", out var peer)
                && System.Net.IPAddress.TryParse(peer.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }

            if (context.Request.Headers.TryGetValue("x-test-tls-cert", out var cert))
            {
                context.Connection.ClientCertificate = X509CertificateLoader.LoadCertificate(
                    Convert.FromBase64String(cert.ToString()));
            }

            return next();
        });
        _app.MapDistributionModuleWorker();

        _app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
            .Register(new FakeModuleInvocationHandler("retrieval"));

        await _app.StartAsync();

        _channel = GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = _app.GetTestServer().CreateHandler(),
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
    public async Task Invoke_WithSpoofedForwardedHeaderAndNoTrustedProxyConfigured_IsRejected()
    {
        var metadata = new Metadata
        {
            { "x-forwarded-client-cert", Convert.ToBase64String(_allowedClientCertificate.RawData) },
            { "x-test-peer", "10.1.2.3" },
        };

        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(CreateRequest(), metadata, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_DirectWithNoCertificateAtAll_IsRejected()
    {
        var exception = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.InvokeAsync(CreateRequest(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unauthenticated, exception.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithARealPeerCertificate_StillSucceedsWithoutAnyTrustedProxy()
    {
        var metadata = new Metadata
        {
            { "x-test-tls-cert", Convert.ToBase64String(_allowedClientCertificate.RawData) },
        };

        var response = await _client.InvokeAsync(
            CreateRequest(), metadata, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(response.Success);
    }

    private DistInvokeRequest CreateRequest()
    {
        var claim = _signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        return new DistInvokeRequest
        {
            TenantId = "tenant-a",
            Capability = "retrieval",
            Operation = "search",
            CorrelationId = Guid.NewGuid().ToString("N"),
            Payload = ByteString.CopyFrom(Encoding.UTF8.GetBytes("hello world")),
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
