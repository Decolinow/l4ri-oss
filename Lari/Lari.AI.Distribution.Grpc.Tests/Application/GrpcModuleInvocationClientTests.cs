using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Tests.Infrastructure;
using Xunit;
using GrpcChannelConnection = Grpc.Net.Client.GrpcChannel;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

public sealed class GrpcModuleInvocationClientTests
{
    [Fact]
    public async Task InvokeAsync_MtlsTargetWithoutCertificateProvider_FailsFast()
    {
        var client = new GrpcModuleInvocationClient();
        var target = new DistributionTarget(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.Mtls,
            ServiceToken: "token", IsDefault: true, TimeSpan.FromSeconds(30));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.InvokeAsync(target, CreateRequest(), TestContext.Current.CancellationToken));

        Assert.Contains("Mtls", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_MtlsTargetWithCertificateProvider_AttemptsTheCall()
    {
        using var certificate = TestCertificates.CreateSelfSigned("distribution-test-client");
        var client = new GrpcModuleInvocationClient(
            channelFactory: _ => GrpcChannelConnection.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = new UnavailableHttpHandler(),
            }),
            clientCertificateProvider: _ => certificate);
        var target = new DistributionTarget(
            "cluster-a", "retrieval", new Uri("https://worker-a:5443"), DistributionAuthMode.Mtls,
            ServiceToken: "token", IsDefault: true, TimeSpan.FromSeconds(5));

        // Reaching the wire proves the mTLS channel (with the resolved
        // certificate) was built instead of failing fast on a missing one.
        await Assert.ThrowsAsync<RpcException>(() =>
            client.InvokeAsync(target, CreateRequest(), TestContext.Current.CancellationToken));

        client.Dispose();
    }

    private static ModuleInvocationRequest CreateRequest()
        => new(
            TenantId: "tenant-a",
            Capability: "retrieval",
            Operation: "search",
            CorrelationId: Guid.NewGuid().ToString("N"),
            Claim: new TenantClaim("tenant-a", "retrieval", "search", "cluster-a", DateTimeOffset.UtcNow.AddMinutes(5), "nonce", "signature"),
            Payload: System.Text.Encoding.UTF8.GetBytes("hello"));

    private sealed class UnavailableHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
