using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Meta.Tests;

/// <summary>The Graph API version and the upload mode are declared as choices, and the defaults satisfy them.</summary>
public sealed class MetaModuleParameterMetadataTests
{
    private static ModuleDescriptor[] Descriptors()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        services.AddMeta(configuration);
        services.AddInstagram(configuration);
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToArray();
    }

    [Fact]
    public void ApiVersionIsAChoiceWithAFormatAndAValidDefault()
    {
        var versions = Descriptors().SelectMany(d => d.Parameters).Where(p => p.Name == "ApiVersion").ToArray();

        Assert.Equal(2, versions.Length);
        foreach (var version in versions)
        {
            Assert.Equal(ModuleParameterType.Enum, version.Type);
            Assert.True(version.AllowCustomValue);
            Assert.NotEmpty(version.AllowedValues!);
            Assert.Null(ModuleParameterTypes.Validate(version, version.DefaultValue));
            Assert.Null(ModuleParameterTypes.Validate(version, "v28.1"));
            Assert.NotNull(ModuleParameterTypes.Validate(version, "latest"));
        }
    }

    [Fact]
    public void PhotoUploadModeOffersExactlyTheModesTheAdapterAccepts()
    {
        var mode = Descriptors().SelectMany(d => d.Parameters).Single(p => p.Name == "PhotoUploadMode");

        Assert.Equal(["Auto", "Url", "Binary"], mode.AllowedValues!.Select(o => o.Value));
        Assert.NotNull(ModuleParameterTypes.Validate(mode, "Stream"));
        Assert.Null(ModuleParameterTypes.Validate(mode, "binary"));
    }
}
