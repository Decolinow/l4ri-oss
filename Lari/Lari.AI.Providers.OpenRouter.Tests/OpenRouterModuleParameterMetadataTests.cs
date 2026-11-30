using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.OpenRouter.Tests;

public sealed class OpenRouterModuleParameterMetadataTests
{
    private static IReadOnlyDictionary<string, ModuleParameterDefinition> Parameters()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddOpenRouter();
        var descriptor = services.BuildServiceProvider().GetServices<ModuleDescriptor>().Single(candidate => candidate.Name == "openrouter");
        return descriptor.Parameters.ToDictionary(parameter => parameter.Name);
    }

    [Fact]
    public void Model_OffersTheProviderCatalogAndAllowsACustomId()
    {
        var model = Parameters()["Model"];

        Assert.Equal(ModuleParameterOptionsSources.ModelCatalog, model.OptionsSource);
        Assert.True(model.AllowCustomValue);
        Assert.Equal("Default model", model.DisplayName);
    }

    [Fact]
    public void TimeoutIsBoundedLikeTheClientChecksIt()
    {
        var timeout = Parameters()["TimeoutSeconds"];

        Assert.Equal(ModuleParameterType.Int, timeout.Type);
        Assert.Equal(1m, timeout.Min);
        Assert.Equal(3600m, timeout.Max);
        Assert.NotNull(ModuleParameterTypes.Validate(timeout, "0"));
        Assert.NotNull(ModuleParameterTypes.Validate(timeout, "3601"));
        Assert.Null(ModuleParameterTypes.Validate(timeout, "600"));
    }
}
