using Lari.AI.Core.Modules.Domain;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

/// <summary>The declared types, choices and formats of the module parameters are consistent and accept their own defaults.</summary>
public sealed class ModuleDescriptorMetadataTests
{
    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddVertexAIChatClient();
        services.AddGoogleMediaGeneration();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static ModuleDescriptor Descriptor(string name) => Descriptors().Single(descriptor => descriptor.Name == name);

    [Fact]
    public void EveryParameterAcceptsItsOwnDefaultAndDeclaresItsLimits()
    {
        foreach (var module in new[] { "google", "google-media" })
        {
            foreach (var parameter in Descriptor(module).Parameters.Where(p => !p.IsSecret))
            {
                var label = $"{module}.{parameter.Name}";
                if (!string.IsNullOrEmpty(parameter.DefaultValue))
                {
                    Assert.True(ModuleParameterTypes.Validate(parameter, parameter.DefaultValue) is null, $"{label}: the default is rejected");
                }

                if (parameter.Type is ModuleParameterType.Int or ModuleParameterType.Decimal)
                {
                    Assert.True(parameter.Min is not null, $"{label}: numeric parameter without a lower bound");
                }

                if (parameter.Type == ModuleParameterType.Enum)
                {
                    Assert.True(parameter.AllowedValues is { Count: > 0 } || parameter.OptionsSource is not null, $"{label}: enum without choices");
                }

                if (parameter.ValidationPattern is not null)
                {
                    Assert.False(string.IsNullOrWhiteSpace(parameter.FormatHint), $"{label}: a format pattern needs a hint");
                }
            }
        }
    }

    [Fact]
    public void DefaultThinkingLevel_IsAnAgentOverridableEnumWithNoDefault()
    {
        var level = Descriptor("google").Parameters.Single(p => p.Name == "DefaultThinkingLevel");

        Assert.True(level.AgentOverridable);
        Assert.Null(level.DefaultValue);
        Assert.Equal(["minimal", "low", "medium", "high"], level.AllowedValues!.Select(o => o.Value));
        Assert.Null(ModuleParameterTypes.Validate(level, "high"));
        Assert.NotNull(ModuleParameterTypes.Validate(level, "extreme"));
    }
}
