using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

public sealed class GrpcControlPlaneQueryClientTests
{
    [Fact]
    public async Task QueryAsync_MtlsWorkerWithoutCertificateProvider_FailsFast()
    {
        var options = Options.Create(new ModuleWorkerOptions
        {
            ControlPlaneEndpoint = new Uri("https://control-plane:5443"),
            AuthMode = DistributionAuthMode.Mtls,
            ServiceToken = "token",
        });
        var client = new GrpcControlPlaneQueryClient(options);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.QueryAsync(CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Contains("Mtls", exception.Message, StringComparison.OrdinalIgnoreCase);
        client.Dispose();
    }

    [Fact]
    public async Task QueryAsync_ServiceTokenWorker_AttemptsTheCall()
    {
        var options = Options.Create(new ModuleWorkerOptions
        {
            ControlPlaneEndpoint = new Uri("https://control-plane:5443"),
            AuthMode = DistributionAuthMode.ServiceToken,
            ServiceToken = "token",
        });
        var client = new GrpcControlPlaneQueryClient(
            options,
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new UnavailableHttpHandler(),
            }));

        // Reaching the wire proves a ServiceToken worker needs no client
        // certificate for the query path.
        await Assert.ThrowsAsync<RpcException>(() =>
            client.QueryAsync(CreateRequest(), TestContext.Current.CancellationToken));

        client.Dispose();
    }

    private static ControlPlaneQueryRequest CreateRequest()
        => new(
            TenantId: "tenant-a",
            Capability: "retrieval",
            TargetName: "cluster-a",
            QueryName: "resolve-rag-policy",
            Claim: new TenantClaim("tenant-a", "retrieval", "resolve-rag-policy", "cluster-a", DateTimeOffset.UtcNow.AddMinutes(5), "nonce", "signature"),
            Parameters: new Dictionary<string, string>());

    private sealed class UnavailableHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
