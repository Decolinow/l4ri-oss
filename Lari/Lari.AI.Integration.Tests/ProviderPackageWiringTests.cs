using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Integration.Tests;

/// <summary>
/// P6: the reference host now calls the
/// parameterless <c>AddOpenRouter</c>/<c>AddZAI</c>/<c>AddVertexAIChatClient</c>/
/// <c>AddBedrockChatClient</c>/<c>AddPollinations</c> overloads, with all values
/// resolved host-configâ€“first via <c>IOptions&lt;T&gt;</c> + <c>IConfiguration</c>.
/// This test builds that same shape with all five providers and proves
/// resolution and factory-name-collision safety.
/// </summary>
public sealed class ProviderPackageWiringTests
{
    private static IServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        // IConfiguration is now required by AddOptions<T>.Configure<IConfiguration>
        // inside each provider's parameterless Add*() overload (P6).
        services.AddSingleton<IConfiguration>(Mock.Of<IConfiguration>(m =>
            m[It.IsAny<string>()] == null));
        return services;
    }

    [Fact]
    public void AllFiveProviders_RegisterWithoutResolutionErrorsOrFactoryNameCollisions()
    {
        var services = CreateServices();
        services.AddOpenRouter(options =>
        {
            options.ApiKey = "test-openrouter-key";
            options.Model = "openrouter/free";
        });
        services.AddZAI(options =>
        {
            options.ApiKey = "test-zai-key";
            options.Model = "glm-4.5";
        });
        services.AddVertexAIChatClient(options =>
        {
            options.ProjectId = "test-project";
            options.Location = "us-central1";
        });
        services.AddBedrockChatClient(options =>
        {
            options.Region = "us-east-1";
            options.AccessKey = "test-access-key";
            options.SecretKey = "test-secret-key";
        });
        services.AddPollinations(options =>
        {
            options.ApiKey = "test-pollinations-key";
            options.Model = "openai";
        });

        using var provider = services.BuildServiceProvider();

        // OpenRouter/ZAI clients are plain HTTP clients â€” safe to resolve here.
        // Google/Amazon build real gRPC/AWS SDK clients at construction time
        // (channel/credential setup), which needs live network access even
        // with fake keys â€” consistent with this project's "live provider
        // tests are opt-in, excluded from normal runs" policy (see the
        // testing strategy section of the technical spec). Their descriptor/
        // factory registrations (checked below) are what the wiring actually
        // adds; constructing the live client is exercised by the app, not
        // this test.
        Assert.NotNull(provider.GetRequiredService<OpenRouterChatClient>());
        Assert.NotNull(provider.GetRequiredService<IChatClient>());

        // Mirrors TenantAwareChatClientProvider's constructor exactly â€” this
        // throws ArgumentException on a duplicate key if any two factories
        // share a ModuleName.
        var factories = provider.GetServices<IChatClientFactory>().ToArray();
        var factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(5, factoryMap.Count);
        Assert.Contains("openrouter", factoryMap.Keys);
        Assert.Contains("zai", factoryMap.Keys);
        Assert.Contains("google", factoryMap.Keys);
        Assert.Contains("amazon", factoryMap.Keys);
        Assert.Contains("pollinations", factoryMap.Keys);

        // every model provider also registers an
        // IEmbeddingGeneratorFactory so TenantAwareEmbeddingGeneratorProvider
        // can build a generator per module from per-tenant config.
        var embeddingFactories = provider.GetServices<IEmbeddingGeneratorFactory>().ToArray();
        var embeddingFactoryMap = embeddingFactories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(5, embeddingFactoryMap.Count);
        Assert.Contains("openrouter", embeddingFactoryMap.Keys);
        Assert.Contains("zai", embeddingFactoryMap.Keys);
        Assert.Contains("google", embeddingFactoryMap.Keys);
        Assert.Contains("amazon", embeddingFactoryMap.Keys);
        Assert.Contains("pollinations", embeddingFactoryMap.Keys);

        // Each ModuleDescriptor declares real Parameters (ApiKey, Model, etc.)
        var descriptors = provider.GetServices<ModuleDescriptor>()
            .Where(d => d.Category == ModuleCategory.ModelProvider)
            .ToArray();
        Assert.Equal(5, descriptors.Length);
        Assert.All(descriptors, d => Assert.NotEmpty(d.Parameters));
    }

    /// <summary>
    /// P6: the parameterless overloads register the same shape, with values
    /// resolved from IConfiguration.  Since the mock config returns null for
    /// every key, all options get their default (empty/fallback) values â€”
    /// still safe to resolve, just unconfigured.
    /// </summary>
    [Fact]
    public void AllFiveProviders_ParameterlessOverloads_RegisterWithoutResolutionErrorsOrCollisions()
    {
        var services = CreateServices();
        services.AddOpenRouter();
        services.AddZAI();
        services.AddVertexAIChatClient();
        services.AddBedrockChatClient();
        services.AddPollinations();

        using var provider = services.BuildServiceProvider();

        var factories = provider.GetServices<IChatClientFactory>().ToArray();
        var factoryMap = factories.ToDictionary(f => f.ModuleName, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(5, factoryMap.Count);

        var descriptors = provider.GetServices<ModuleDescriptor>()
            .Where(d => d.Category == ModuleCategory.ModelProvider)
            .ToArray();
        Assert.Equal(5, descriptors.Length);
        Assert.All(descriptors, d => Assert.NotEmpty(d.Parameters));

        // P6: the parameterless overload now registers client/pricing/embedding
        // via IOptions<T> (resolved from IConfiguration), so the types ARE
        // resolvable â€” just with default/empty values since the mock config
        // returns null for every key.
        Assert.NotNull(provider.GetService<OpenRouterChatClient>());
        Assert.NotNull(provider.GetService<IChatClient>());
    }

    /// <summary>
    /// P6 acceptance criteria: setting only
    /// <c>Modules__openrouter__ApiKey</c> in configuration â€” no
    /// <c>Action&lt;OpenRouterOptions&gt;</c> call anywhere â€” is sufficient
    /// for OpenRouter to resolve a correctly-configured client end to end,
    /// with zero provider-specific env-var-name knowledge in the host.
    /// </summary>
    [Fact]
    public void AddOpenRouter_ParameterlessWithOnlyHostConfigKey_ResolvesConfiguredClient()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:openrouter:ApiKey"] = "host-configured-key",
            })
            .Build();
        services.AddSingleton<IConfiguration>(configuration);

        services.AddOpenRouter();

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<OpenRouterOptions>>().Value;
        Assert.Equal("host-configured-key", options.ApiKey);

        Assert.NotNull(provider.GetRequiredService<OpenRouterChatClient>());
    }
}
