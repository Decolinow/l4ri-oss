using Lari.AI.Distribution.Grpc.Application;
using Lari.AI.Distribution.Grpc.Configuration;
using Xunit;

namespace Lari.AI.Distribution.Grpc.Tests.Application;

/// <summary>The outbound channel follows the message limits of the transport options instead of the library default of 4 MiB.</summary>
public sealed class GrpcModuleInvocationClientMessageSizeTests
{
    [Fact]
    public void TheChannelOptionsCarryTheConfiguredLimits()
    {
        var options = GrpcModuleInvocationClient.CreateChannelOptions(new DistributionTransportOptions
        {
            MaxReceiveMessageSize = 16 * 1024 * 1024,
            MaxSendMessageSize = 8 * 1024 * 1024,
        });

        Assert.Equal(16 * 1024 * 1024, options.MaxReceiveMessageSize);
        Assert.Equal(8 * 1024 * 1024, options.MaxSendMessageSize);
    }

    [Fact]
    public void WithoutConfigurationTheChannelKeepsTheFourMebibyteDefault()
    {
        var options = GrpcModuleInvocationClient.CreateChannelOptions(new DistributionTransportOptions());

        Assert.Equal(4 * 1024 * 1024, options.MaxReceiveMessageSize);
        Assert.Equal(4 * 1024 * 1024, options.MaxSendMessageSize);
    }
}

/// <summary>The control-plane query channel follows the same limits, so an answer the control plane may send is not refused.</summary>
public sealed class GrpcControlPlaneQueryClientMessageSizeTests
{
    [Fact]
    public void TheChannelOptionsOfTheQueryClientCarryTheConfiguredLimits()
    {
        using var client = new GrpcControlPlaneQueryClient(
            Microsoft.Extensions.Options.Options.Create(new ModuleWorkerOptions()),
            transportOptions: Microsoft.Extensions.Options.Options.Create(new DistributionTransportOptions
            {
                MaxReceiveMessageSize = 16 * 1024 * 1024,
                MaxSendMessageSize = 8 * 1024 * 1024,
            }));

        var options = client.CreateChannelOptions();

        Assert.Equal(16 * 1024 * 1024, options.MaxReceiveMessageSize);
        Assert.Equal(8 * 1024 * 1024, options.MaxSendMessageSize);
    }
}
