using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

/// <summary>The compaction target ratio separates the trigger from the size a pass compacts to (hysteresis).</summary>
public sealed class CompactionTargetOptionsTests
{
    private static ServiceProvider Build(Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariAgentExecutionRuntime(
            new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>()).Build());
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Defaults_TargetIsBelowTheTrigger()
    {
        using var provider = Build();
        var budget = provider.GetRequiredService<RuntimeContextOptions>().Resolve(null);

        Assert.Equal(0.85, budget.CompactionTriggerRatio);
        Assert.Equal(0.60, budget.CompactionTargetRatio);
    }

    [Fact]
    public void GlobalAndPerModelValues_AreRead()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Runtime:Context:CompactionTargetRatio"] = "0.5",
            ["Runtime:Context:Models:openai/gpt-4o:CompactionTargetRatio"] = "0.4"
        });
        var options = provider.GetRequiredService<RuntimeContextOptions>();

        Assert.Equal(0.5, options.Resolve(null).CompactionTargetRatio);
        var model = options.Resolve(new ChatClientMetadata("openai", new Uri("https://example.invalid"), "gpt-4o"));
        Assert.Equal(0.4, model.CompactionTargetRatio);
    }

    [Fact]
    public void ModelThatLowersOnlyTheTrigger_StillGetsATargetBelowIt()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["Runtime:Context:Models:openai/gpt-4o:CompactionTriggerRatio"] = "0.5"
        });
        var model = provider.GetRequiredService<RuntimeContextOptions>()
            .Resolve(new ChatClientMetadata("openai", new Uri("https://example.invalid"), "gpt-4o"));

        Assert.Equal(0.5, model.CompactionTriggerRatio);
        Assert.True(model.CompactionTargetRatio < model.CompactionTriggerRatio);
    }

    [Theory]
    [InlineData("Runtime:Context:CompactionTargetRatio", "0.85")]
    [InlineData("Runtime:Context:CompactionTargetRatio", "0.95")]
    [InlineData("Runtime:Context:CompactionTargetRatio", "0.05")]
    [InlineData("Runtime:Context:CompactionTargetRatio", "abc")]
    [InlineData("Runtime:Context:Models:m:CompactionTargetRatio", "0.9")]
    public void InvalidTarget_IsRejectedAtRegistrationWithThePath(string key, string value)
    {
        var path = key[..key.LastIndexOf(':')];
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariAgentExecutionRuntime(configuration));

        Assert.Equal(
            $"{path}:CompactionTargetRatio must be a number greater than 0 and less than CompactionTriggerRatio.",
            exception.Message);
    }
}
