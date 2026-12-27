using Grpc.Net.Client.Configuration;
using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Xunit;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

/// <summary>By default one channel holds one connection; round robin resolves every address of the name and spreads calls over them.</summary>
public sealed class GrpcLoadBalancingTests
{
    [Fact]
    public void ByDefaultTheEndpointIsUsedAsItIs()
    {
        var (address, options) = GrpcChannelTarget.Resolve(new Uri("http://worker:8080"), new DistributionTransportOptions());

        Assert.Equal("http://worker:8080/", address);
        Assert.Null(options.ServiceConfig);
        Assert.Null(options.Credentials);
    }

    [Theory]
    [InlineData("http://worker:8080", "dns:///worker:8080")]
    [InlineData("https://worker.internal", "dns:///worker.internal:443")]
    public void RoundRobinResolvesTheNameAndBalancesCalls(string endpoint, string expected)
    {
        var (address, options) = GrpcChannelTarget.Resolve(
            new Uri(endpoint), new DistributionTransportOptions { LoadBalancing = DistributionLoadBalancing.RoundRobin });

        Assert.Equal(expected, address);
        Assert.IsType<RoundRobinConfig>(Assert.Single(options.ServiceConfig!.LoadBalancingConfigs));
        Assert.NotNull(options.Credentials);
        Assert.NotNull(options.ServiceProvider);

        // The channel accepts the combination: no connection is made until the first call.
        using var channel = global::Grpc.Net.Client.GrpcChannel.ForAddress(address, options);
    }
}
