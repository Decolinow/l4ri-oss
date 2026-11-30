using Lari.AI.Runtime.Modules.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Application;

/// <summary>
/// Phase 1.7 (the distribution contract): placement
/// resolution and DI wiring for <see cref="DistributedModuleRegistration"/>.
/// </summary>
public sealed class DistributedModuleRegistrationTests
{
    [Fact]
    public void ResolvePlacement_defaults_to_InProcess_when_key_is_missing()
    {
        var configuration = BuildConfiguration();

        var placement = DistributedModuleRegistration.ResolvePlacement("retrieval", configuration);

        Assert.Equal(ModulePlacement.InProcess, placement);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("")]
    [InlineData("InProcess")]
    public void ResolvePlacement_falls_back_to_InProcess_for_any_non_Remote_value(string value)
    {
        var configuration = BuildConfiguration(("Modules:retrieval:Placement", value));

        var placement = DistributedModuleRegistration.ResolvePlacement("retrieval", configuration);

        Assert.Equal(ModulePlacement.InProcess, placement);
    }

    [Theory]
    [InlineData("Remote")]
    [InlineData("remote")]
    [InlineData("REMOTE")]
    public void ResolvePlacement_recognizes_Remote_case_insensitively(string value)
    {
        var configuration = BuildConfiguration(("Modules:retrieval:Placement", value));

        var placement = DistributedModuleRegistration.ResolvePlacement("retrieval", configuration);

        Assert.Equal(ModulePlacement.Remote, placement);
    }

    [Fact]
    public void ResolvePlacement_is_scoped_per_capability_name()
    {
        var configuration = BuildConfiguration(("Modules:retrieval:Placement", "Remote"));

        Assert.Equal(ModulePlacement.Remote, DistributedModuleRegistration.ResolvePlacement("retrieval", configuration));
        Assert.Equal(ModulePlacement.InProcess, DistributedModuleRegistration.ResolvePlacement("memory", configuration));
    }

    [Fact]
    public void AddDistributedCapability_registers_the_local_implementation_by_default()
    {
        var services = new ServiceCollection();
        var configuration = BuildConfiguration();

        services.AddDistributedCapability<IFakePort, LocalFakePort, RemoteFakePort>("retrieval", configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<LocalFakePort>(provider.GetRequiredService<IFakePort>());
    }

    [Fact]
    public void AddDistributedCapability_registers_the_remote_implementation_when_placement_is_Remote()
    {
        var services = new ServiceCollection();
        var configuration = BuildConfiguration(("Modules:retrieval:Placement", "Remote"));

        services.AddDistributedCapability<IFakePort, LocalFakePort, RemoteFakePort>("retrieval", configuration);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<RemoteFakePort>(provider.GetRequiredService<IFakePort>());
    }

    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] entries)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    private interface IFakePort;
    private sealed class LocalFakePort : IFakePort;
    private sealed class RemoteFakePort : IFakePort;
}
