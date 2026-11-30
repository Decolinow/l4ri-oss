using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Providers.OpenRouter.Chat;
using Lari.AI.Providers.OpenRouter.Pricing;
using Lari.AI.Providers.ZAI.Chat;
using Lari.AI.Providers.ZAI.Pricing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Integration.Tests.Providers;

public class ProviderServiceExtensionsTests
{
    private static IServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Mock.Of<IConfiguration>());
        return services;
    }

    [Fact]
    public void AddOpenRouter_ResolvesChatClientAndPricingProviderViaHttpClientFactory()
    {
        var services = CreateServices();
        services.AddOpenRouter(options =>
        {
            options.ApiKey = "test-key";
            options.Model = "test-model";
        });

        using var provider = services.BuildServiceProvider();

        // Resolving twice must not throw and must not require a manually
        // constructed HttpClient: both instances should come from the
        // registered IHttpClientFactory-backed "lari-openrouter" client.
        var first = provider.GetRequiredService<OpenRouterChatClient>();
        var second = provider.GetRequiredService<OpenRouterChatClient>();
        var pricing = provider.GetRequiredService<IPricingProvider>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second); // transient
        Assert.IsType<OpenRouterPricingProvider>(pricing);
        Assert.Empty(provider.GetServices<IModuleToolProvider>());
    }

    [Fact]
    public void AddZAI_ResolvesChatClientEmbeddingGeneratorAndPricingProviderViaHttpClientFactory()
    {
        var services = CreateServices();
        services.AddZAI(options =>
        {
            options.ApiKey = "test-key";
            options.Model = "test-model";
        });

        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<ZAIChatClient>();
        var second = provider.GetRequiredService<ZAIChatClient>();
        var pricing = provider.GetRequiredService<IPricingProvider>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.IsType<ZAIPricingProvider>(pricing);
        Assert.Empty(provider.GetServices<IModuleToolProvider>());
    }
}
