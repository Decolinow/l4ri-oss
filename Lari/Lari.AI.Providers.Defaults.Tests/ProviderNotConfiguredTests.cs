using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Defaults.Tests;

/// <summary>
/// The real chat and embedding factories, behind the real tenant-aware providers and the real module descriptors: a provider that
/// is enabled but has no key (or no project) fails with the typed error that names the missing parameter, not with the factory's
/// KeyNotFoundException or, for an embedding generator, with a provider 401 on the first call.
/// </summary>
public sealed class ProviderNotConfiguredTests
{
    private const string Tenant = "tenant-a";

    private static IReadOnlyList<ModuleDescriptor> Descriptors()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddZAI();
        services.AddOpenRouter();
        services.AddVertexAIChatClient();
        services.AddAnthropic();
        return services.BuildServiceProvider().GetServices<ModuleDescriptor>().ToList();
    }

    private static async Task<InMemoryModuleEnablementStore> EnabledAsync(string module)
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, module, true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        return enablement;
    }

    [Theory]
    [InlineData("openrouter", "ApiKey")]
    [InlineData("zai", "ApiKey")]
    [InlineData("anthropic", "ApiKey")]
    [InlineData("google", "ProjectId")]
    public async Task AChatProviderWithoutAKey_FailsWithTheTypedErrorThatNamesTheKey(string module, string missing)
    {
        var descriptor = Descriptors().Single(d => d.Name == module);
        IChatClientFactory factory = module switch
        {
            "openrouter" => new Lari.AI.Providers.OpenRouter.Chat.OpenRouterChatClientFactory(),
            "zai" => new Lari.AI.Providers.ZAI.Chat.ZAIChatClientFactory(),
            "anthropic" => new Lari.AI.Providers.Anthropic.Chat.AnthropicChatClientFactory(new NoHttpClientFactory()),
            _ => new Lari.AI.Providers.Google.Chat.VertexAIChatClientFactory(),
        };
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            await EnabledAsync(module),
            [factory],
            new InMemoryModuleConfigStore(),
            encryptionService: null,
            new InMemoryModuleRegistry([descriptor]),
            new ConfigurationBuilder().Build());

        var exception = await Assert.ThrowsAsync<ModuleNotConfiguredException>(() =>
            provider.GetClientAsync(module, Tenant, cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal([missing], exception.MissingParameters);
        Assert.Equal($"The provider {module} is enabled but not configured: set {missing} in Admin > Modules", exception.Message);
    }

    [Theory]
    [InlineData("openrouter", "ApiKey")]
    [InlineData("zai", "ApiKey")]
    [InlineData("google", "ProjectId")]
    public async Task AnEmbeddingProviderWithoutItsRequiredSetting_FailsAtCreationWithTheTypedError(string module, string missing)
    {
        var descriptor = Descriptors().Single(d => d.Name == module);
        IEmbeddingGeneratorFactory factory = module switch
        {
            "openrouter" => new Lari.AI.Providers.OpenRouter.Embeddings.OpenRouterEmbeddingGeneratorFactory(),
            "zai" => new Lari.AI.Providers.ZAI.Embeddings.ZAIEmbeddingGeneratorFactory(),
            _ => new Lari.AI.Providers.Google.Embeddings.VertexAIEmbeddingGeneratorFactory(),
        };
        var provider = new TenantAwareEmbeddingGeneratorProvider(
            new FailingDefaultGenerator(),
            [factory],
            await EnabledAsync(module),
            new InMemoryModuleConfigStore(),
            encryptionService: null,
            new InMemoryModuleRegistry([descriptor]),
            new ConfigurationBuilder().Build());

        var exception = await Assert.ThrowsAsync<ModuleNotConfiguredException>(async () =>
            await provider.GetGeneratorAsync(module, Tenant, TestContext.Current.CancellationToken));

        Assert.Equal([missing], exception.MissingParameters);
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FailingDefaultGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata { get; } = new("default");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
