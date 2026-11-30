using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Mcp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class CoreIntegrationManagementServiceExtensionsTests
{
    [Fact]
    public void RegistersConfiguredMcpAllowlistAndDefaultManagementService()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:Mcp:AllowedCommands:0"] = "git",
                ["Integrations:Mcp:AllowedCommands:1"] = "node"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddLariCoreIntegrationManagementServices(configuration);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(McpCommandAllowlist));
        var managementRegistration = Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IIntegrationManagementService));
        Assert.Equal(typeof(DefaultIntegrationManagementService), managementRegistration.ImplementationType);

        using var provider = services.BuildServiceProvider();
        var allowlist = provider.GetRequiredService<McpCommandAllowlist>();
        Assert.True(allowlist.IsAllowed("git"));
        Assert.True(allowlist.IsAllowed("node"));
        Assert.False(allowlist.IsAllowed("sh"));
    }

    [Fact]
    public void PreservesHostProvidedManagementServiceAndAllowlist()
    {
        var configuration = new ConfigurationBuilder().Build();
        var managementService = Mock.Of<IIntegrationManagementService>();
        var allowlist = new McpCommandAllowlist(["git"]);
        var services = new ServiceCollection();
        services.AddSingleton(managementService);
        services.AddSingleton(allowlist);

        services.AddLariCoreIntegrationManagementServices(configuration);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IIntegrationManagementService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(McpCommandAllowlist));
        using var provider = services.BuildServiceProvider();
        Assert.Same(managementService, provider.GetRequiredService<IIntegrationManagementService>());
        Assert.Same(allowlist, provider.GetRequiredService<McpCommandAllowlist>());
    }
}
