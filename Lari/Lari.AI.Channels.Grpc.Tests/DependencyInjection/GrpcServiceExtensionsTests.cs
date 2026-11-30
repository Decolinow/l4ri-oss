using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Configuration;
using Lari.AI.Channels.Grpc.Endpoints;
using Lari.AI.Channels.Grpc.Tests.Infrastructure;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.Grpc.Tests.DependencyInjection;

public sealed class GrpcServiceExtensionsTests
{
    [Fact]
    public void AddGrpcChannel_IsDisabledByDefault()
    {
        var provider = BuildProvider();

        Assert.False(provider.GetRequiredService<GrpcChannelOptions>().Enabled);
    }

    [Fact]
    public void AddGrpcChannel_RegistersSelfRegisteredModuleDescriptor()
    {
        var provider = BuildProvider();

        var descriptor = Assert.Single(
            provider.GetServices<ModuleDescriptor>(),
            d => d.Name == "grpc");

        Assert.Equal(ModuleCategory.Channels, descriptor.Category);
        Assert.Equal("gRPC Channel", descriptor.DisplayName);
        Assert.Contains(descriptor.Parameters, p => p.Name == "Enabled");
        Assert.Contains(descriptor.Parameters, p => p.Name == "ServerName");
        Assert.Contains(descriptor.Parameters, p => p.Name == "MaxReceiveMessageSize");
        Assert.Contains(descriptor.Parameters, p => p.Name == "MaxSendMessageSize");
        Assert.Contains(descriptor.Parameters, p => p.Name == "EnableStreaming");
    }

    [Fact]
    public void AddGrpcChannel_RegistersPortImplementations()
    {
        var provider = BuildProvider();

        Assert.IsType<GrpcEndpointRegistry>(
            provider.GetRequiredService<IGrpcEndpointRegistry>());
        Assert.IsType<ServiceTokenTenantResolver>(
            provider.GetRequiredService<IGrpcTenantResolver>());
        Assert.IsType<DefaultGrpcRuntimeExecutor>(
            provider.GetRequiredService<IGrpcRuntimeExecutor>());
        Assert.IsType<ExecuteAgentEndpoint>(
            provider.GetRequiredService<IGrpcAgentExecutionEndpoint>());
        Assert.NotNull(provider.GetRequiredService<GrpcChannelApplicationService>());
    }

    [Fact]
    public void AddGrpcChannel_RegistryContainsDefaultEndpoint()
    {
        var provider = BuildProvider();
        var registry = provider.GetRequiredService<IGrpcEndpointRegistry>();

        Assert.True(registry.TryGet("ExecuteAgent", out var endpoint));
        Assert.True(endpoint.SupportsStreaming);
    }

    [Fact]
    public void AddGrpcChannel_BindsModuleConfigIntoOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:grpc:ServerName"] = "my-grpc",
                ["Modules:grpc:MaxReceiveMessageSize"] = "1024",
                ["Modules:grpc:MaxSendMessageSize"] = "2048",
                ["Modules:grpc:EnableStreaming"] = "false",
                ["Modules:grpc:Enabled"] = "true",
                ["Modules:grpc:ServiceTokens:0:TenantId"] = "tenant-a",
                ["Modules:grpc:ServiceTokens:0:TokenHash"] = TokenHashOf("token-a"),
            })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.Equal("my-grpc", options.ServerName);
        Assert.Single(options.ServiceTokens);
        Assert.Equal("tenant-a", options.ServiceTokens[0].TenantId);
        Assert.Equal(1024, options.MaxReceiveMessageSize);
        Assert.Equal(2048, options.MaxSendMessageSize);
        Assert.False(options.EnableStreaming);
        Assert.True(options.Enabled);
    }

    [Fact]
    public void AddGrpcChannel_BindsEnvironmentVariablesAsFallback()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRPC_SERVER_NAME"] = "env-grpc",
                ["GRPC_MAX_RECEIVE_MESSAGE_SIZE"] = "4096",
                ["GRPC_ENABLE_STREAMING"] = "false",
            })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.Equal("env-grpc", options.ServerName);
        Assert.Equal(4096, options.MaxReceiveMessageSize);
        Assert.False(options.EnableStreaming);
        Assert.False(options.Enabled);
    }

    [Theory]
    [InlineData("Modules:grpc:Enabled", "yes")]
    [InlineData("Modules:grpc:Enabled", "not-a-bool")]
    [InlineData("GRPC_ENABLED", "yes")]
    public void AddGrpcChannel_MalformedEnabled_FallsBackToDefault(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.False(options.Enabled);
    }

    [Theory]
    [InlineData("Modules:grpc:MaxReceiveMessageSize", "abc")]
    [InlineData("Modules:grpc:MaxReceiveMessageSize", "-5")]
    [InlineData("GRPC_MAX_RECEIVE_MESSAGE_SIZE", "not-a-number")]
    public void AddGrpcChannel_MalformedMaxReceiveMessageSize_FallsBackToDefault(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.Equal(4 * 1024 * 1024, options.MaxReceiveMessageSize);
    }

    [Theory]
    [InlineData("Modules:grpc:MaxSendMessageSize", "abc")]
    [InlineData("GRPC_MAX_SEND_MESSAGE_SIZE", "not-a-number")]
    public void AddGrpcChannel_MalformedMaxSendMessageSize_FallsBackToDefault(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.Equal(4 * 1024 * 1024, options.MaxSendMessageSize);
    }

    [Theory]
    [InlineData("Modules:grpc:EnableStreaming", "yes")]
    [InlineData("GRPC_ENABLE_STREAMING", "not-a-bool")]
    public void AddGrpcChannel_MalformedEnableStreaming_FallsBackToDefault(string key, string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var provider = BuildProvider(configuration);

        var options = provider.GetRequiredService<IOptions<GrpcChannelOptions>>().Value;
        Assert.True(options.EnableStreaming);
    }

    [Fact]
    public void AddGrpcChannel_EnabledWithoutServiceTokens_FailsClosedAtStartup()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:grpc:Enabled"] = "true" })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => BuildProvider(configuration));

        Assert.Contains("no service tokens are configured", exception.Message);
    }

    [Fact]
    public void AddGrpcChannel_EnabledWithServiceToken_StartsAndRegistersResolver()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:grpc:Enabled"] = "true",
                ["Modules:grpc:ServiceTokens:0:TenantId"] = "tenant-a",
                ["Modules:grpc:ServiceTokens:0:TokenHash"] = TokenHashOf("token-a"),
            })
            .Build();

        var provider = BuildProvider(configuration);

        Assert.IsType<ServiceTokenTenantResolver>(provider.GetRequiredService<IGrpcTenantResolver>());
    }

    [Fact]
    public void AddGrpcChannel_DisabledWithoutServiceTokens_StartsNormally()
    {
        var provider = BuildProvider();

        Assert.False(provider.GetRequiredService<GrpcChannelOptions>().Enabled);
    }

    [Theory]
    [InlineData("not-hex")]
    [InlineData("abcd")]
    public void AddGrpcChannel_MalformedTokenHash_FailsClosedAtStartup(string tokenHash)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:grpc:Enabled"] = "true",
                ["Modules:grpc:ServiceTokens:0:TenantId"] = "tenant-a",
                ["Modules:grpc:ServiceTokens:0:TokenHash"] = tokenHash,
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => BuildProvider(configuration));
    }

    [Fact]
    public void AddGrpcChannel_TokenWithoutTenant_FailsClosedAtStartup()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:grpc:Enabled"] = "true",
                ["Modules:grpc:ServiceTokens:0:TokenHash"] = TokenHashOf("token-a"),
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => BuildProvider(configuration));
    }

    [Fact]
    public void AddGrpcChannel_SameTokenForTwoTenants_FailsClosedAtStartup()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:grpc:Enabled"] = "true",
                ["Modules:grpc:ServiceTokens:0:TenantId"] = "tenant-a",
                ["Modules:grpc:ServiceTokens:0:TokenHash"] = TokenHashOf("shared-token"),
                ["Modules:grpc:ServiceTokens:1:TenantId"] = "tenant-b",
                ["Modules:grpc:ServiceTokens:1:TokenHash"] = TokenHashOf("shared-token"),
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => BuildProvider(configuration));
    }

    private static string TokenHashOf(string token)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static ServiceProvider BuildProvider(IConfiguration? configuration = null)
    {
        configuration ??= new ConfigurationBuilder().Build();

        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IAgentRuntime>(new FakeAgentRuntime(request => FakeAgentRuntime.Sequence()))
            .AddGrpcChannel(configuration)
            .BuildServiceProvider();
    }
}
