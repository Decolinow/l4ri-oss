using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

public sealed class LinkedInModuleParameterMetadataTests
{
    [Theory]
    [InlineData("202401", true)]
    [InlineData("202512", true)]
    [InlineData("202413", false)]
    [InlineData("2024-01", false)]
    [InlineData("latest", false)]
    public void ApiVersionMustBeAYearAndMonth(string value, bool valid)
    {
        var services = new ServiceCollection();
        services.AddLinkedIn(new ConfigurationBuilder().Build());
        var version = services.BuildServiceProvider().GetServices<ModuleDescriptor>()
            .SelectMany(d => d.Parameters).Single(p => p.Name == "ApiVersion");

        Assert.Null(ModuleParameterTypes.Validate(version, version.DefaultValue));
        Assert.Equal(valid, ModuleParameterTypes.Validate(version, value) is null);
    }
}
