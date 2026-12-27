using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Core.Modules.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicModuleParameterMetadataTests
{
    private static IReadOnlyDictionary<string, ModuleParameterDefinition> Parameters()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddAnthropic();
        var descriptor = services.BuildServiceProvider().GetServices<ModuleDescriptor>().Single(candidate => candidate.Name == "anthropic");
        return descriptor.Parameters.ToDictionary(parameter => parameter.Name);
    }

    [Fact]
    public void Model_OffersTheProviderCatalogAndAllowsACustomId()
    {
        var model = Parameters()["Model"];

        Assert.Equal(ModuleParameterOptionsSources.ModelCatalog, model.OptionsSource);
        Assert.True(model.AllowCustomValue);
        Assert.Equal("Default model", model.DisplayName);
        Assert.Contains("Agents choose their own model", model.Description);
    }

    [Theory]
    [InlineData("2026-10-21", true)]
    [InlineData("2023-06-01", true)]
    [InlineData("2027-01-15", true)]
    [InlineData("2026-13-45", false)]
    [InlineData("latest", false)]
    public void ApiVersion_OffersTheKnownVersionsAndAcceptsOtherDates(string value, bool accepted)
    {
        var version = Parameters()["ApiVersion"];

        Assert.Equal(
            [AnthropicOptions.DefaultApiVersion, AnthropicOptions.LegacySamplingApiVersion],
            version.AllowedValues!.Select(option => option.Value));
        Assert.Equal(accepted, ModuleParameterTypes.Validate(version, value) is null);
    }

    [Fact]
    public void FlagsAreBooleansAndLimitsAreBoundedNumbers()
    {
        var parameters = Parameters();

        foreach (var flag in new[] { "PromptCaching", "CacheControlSupported", "CacheTools", "IncludeDeprecatedModels", "ExactTokenCounting", "ServerSideFallback", "StrictTools", "MidConversationToolChanges", "EagerToolInputStreaming", "CodeExecution" })
        {
            Assert.Equal(ModuleParameterType.Bool, ModuleParameterTypes.Resolve(parameters[flag]));
        }

        var retries = parameters["MaxRetries"];
        Assert.Equal(ModuleParameterType.Int, ModuleParameterTypes.Resolve(retries));
        Assert.Equal(0m, retries.Min);
        Assert.Equal(5m, retries.Max);
        Assert.Equal("ms", parameters["RetryBaseDelayMs"].Unit);
    }

    [Fact]
    public void FixedChoicesAreEnumsAndTheApiKeyIsASecret()
    {
        var parameters = Parameters();

        Assert.Equal(["5m", "1h"], parameters["CacheTtl"].AllowedValues!.Select(option => option.Value));
        Assert.Equal(["Automatic", "Explicit"], parameters["CacheMode"].AllowedValues!.Select(option => option.Value));
        Assert.Equal(["Fail", "Auto"], parameters["ForcedToolChoicePolicy"].AllowedValues!.Select(option => option.Value));
        Assert.Equal(5, parameters["DefaultEffort"].AllowedValues!.Count);
        Assert.Equal(ModuleParameterType.Secret, ModuleParameterTypes.Resolve(parameters["ApiKey"]));
        Assert.Equal(ModuleParameterType.Url, ModuleParameterTypes.Resolve(parameters["BaseUrl"]));
    }
}
