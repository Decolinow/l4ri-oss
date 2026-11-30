using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.GoogleGemini.Tests;

/// <summary>The declared types, choices and formats of the module parameters are consistent and accept their own defaults.</summary>
public sealed class ModuleDescriptorMetadataTests
{
    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddGoogleGeminiMedia();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static ModuleDescriptor Descriptor(string name) => Descriptors().Single(descriptor => descriptor.Name == name);

    [Fact]
    public void EveryParameterAcceptsItsOwnDefaultAndDeclaresItsLimits()
    {
        foreach (var module in new[] { "google-gemini-media" })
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
    public void TiersAndThinkingLevelsMatchTheLists()
    {
        var parameters = Descriptor("google-gemini-media").Parameters.ToDictionary(p => p.Name);

        Assert.Equal(GeminiTiers.ImageSizes, parameters["ImageSize"].AllowedValues!.Select(o => o.Value));
        Assert.Equal(GeminiTiers.VideoResolutions, parameters["VideoResolution"].AllowedValues!.Select(o => o.Value));
        Assert.Equal(GeminiOptions.ThinkingLevels, parameters["ThinkingLevel"].AllowedValues!.Select(o => o.Value));
        Assert.Contains(GeminiOptions.DefaultImageModel, parameters["ImageModel"].AllowedValues!.Select(o => o.Value));
        Assert.Contains(GeminiOptions.DefaultVideoModel, parameters["VideoModel"].AllowedValues!.Select(o => o.Value));
        Assert.Contains(GeminiOptions.DefaultApiRevision, parameters["ApiRevision"].AllowedValues!.Select(o => o.Value));
    }
}
