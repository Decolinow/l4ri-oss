using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.Runway.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

/// <summary>The declared types, choices and formats of the module parameters are consistent and accept their own defaults.</summary>
public sealed class ModuleDescriptorMetadataTests
{
    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddRunwayMediaGeneration();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static ModuleDescriptor Descriptor(string name) => Descriptors().Single(descriptor => descriptor.Name == name);

    [Fact]
    public void EveryParameterAcceptsItsOwnDefaultAndDeclaresItsLimits()
    {
        foreach (var module in new[] { "runway-media" })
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
    public void DefaultsAreOffered()
    {
        var parameters = Descriptor("runway-media").Parameters.ToDictionary(p => p.Name);

        Assert.Contains(RunwayOptions.DefaultModel, parameters["Model"].AllowedValues!.Select(o => o.Value));
        Assert.Contains(RunwayOptions.DefaultApiVersion, parameters["ApiVersion"].AllowedValues!.Select(o => o.Value));
        Assert.NotNull(ModuleParameterTypes.Validate(parameters["ApiVersion"], "v1"));
    }
}
