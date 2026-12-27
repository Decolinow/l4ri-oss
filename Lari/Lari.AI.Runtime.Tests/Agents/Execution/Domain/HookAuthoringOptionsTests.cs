using Lari.AI.Runtime.Agents.Execution;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class HookAuthoringOptionsTests
{
    private static IConfiguration Config(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void TheDefaults_RestrictACommand()
    {
        var options = HookAuthoringOptions.Empty;

        Assert.Empty(options.CommandHookTenants);
        Assert.Empty(options.InheritHostEnvironmentTenants);
        Assert.False(options.InheritsHostEnvironment("any"));
        Assert.Null(options.ScratchRoot);
        Assert.Equal(2, options.MaxConcurrentCommandsPerTenant);
        Assert.Equal(16L * 1024 * 1024, options.MaxCommandOutputBytes);
    }

    [Fact]
    public void TheKeys_BindFromConfiguration()
    {
        var options = HookAuthoringOptions.FromConfiguration(Config(new()
        {
            ["Runtime:Hooks:CommandHookTenants:0"] = "a",
            ["Runtime:Hooks:CommandHookTenants:1"] = "b",
            ["Runtime:Hooks:InheritHostEnvironmentTenants:0"] = "B",
            ["Runtime:Hooks:ScratchRoot"] = " /var/lari-scratch ",
            ["Runtime:Hooks:MaxConcurrentCommandsPerTenant"] = "3",
            ["Runtime:Hooks:MaxCommandOutputBytes"] = "2048",
        }));

        Assert.True(options.AllowsCommandHooks("a"));
        Assert.True(options.InheritsHostEnvironment("b"));
        Assert.False(options.InheritsHostEnvironment("a"));
        Assert.Equal("/var/lari-scratch", options.ScratchRoot);
        Assert.Equal(3, options.MaxConcurrentCommandsPerTenant);
        Assert.Equal(2048, options.MaxCommandOutputBytes);
    }

    [Theory]
    [InlineData("MaxConcurrentCommandsPerTenant", "0")]
    [InlineData("MaxCommandOutputBytes", "0")]
    [InlineData("MaxCommandOutputBytes", "-5")]
    public void ALimitBelowOne_IsRefused(string key, string value)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => HookAuthoringOptions.FromConfiguration(Config(new() { [$"Runtime:Hooks:{key}"] = value })));
}
