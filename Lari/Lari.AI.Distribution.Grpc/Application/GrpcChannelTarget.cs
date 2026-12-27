using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Balancer;
using Grpc.Net.Client.Configuration;
using Lari.AI.Distribution.Grpc.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Distribution.Grpc.Application;

/// <summary>The address and channel options of an outbound channel for an endpoint, under the configured load balancing.</summary>
internal static class GrpcChannelTarget
{
    // A new replica is picked up at the next resolution; without a refresh only a failed connection resolves again.
    private static readonly Lazy<IServiceProvider> RefreshingDns = new(static () => new ServiceCollection()
        .AddSingleton<ResolverFactory>(new DnsResolverFactory(refreshInterval: TimeSpan.FromSeconds(30)))
        .BuildServiceProvider());

    public static (string Address, GrpcChannelOptions Options) Resolve(Uri endpoint, DistributionTransportOptions transport)
    {
        var options = GrpcModuleInvocationClient.CreateChannelOptions(transport);
        if (transport.LoadBalancing != DistributionLoadBalancing.RoundRobin)
        {
            return (endpoint.AbsoluteUri, options);
        }

        options.ServiceConfig = new ServiceConfig { LoadBalancingConfigs = { new RoundRobinConfig() } };
        options.Credentials = endpoint.Scheme == Uri.UriSchemeHttps ? ChannelCredentials.SecureSsl : ChannelCredentials.Insecure;
        options.ServiceProvider = RefreshingDns.Value;
        return ($"dns:///{endpoint.Host}:{endpoint.Port}", options);
    }
}
