using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// First coverage for <see cref="TenantAwareChatClientProvider"/> (previously
/// untested — Phase 5's T13c was never picked up), written alongside R6:
/// decrypting <c>IsSecret</c> module-config parameter values before handing
/// them to <see cref="IChatClientFactory"/>. Before this fix, a
/// tenant-configured secret parameter (e.g. a per-tenant OpenRouter API key)
/// was passed to the factory as its still-encrypted stored form.
/// </summary>
public sealed class TenantAwareChatClientProviderTests
{
    private const string EncryptionKey = "unit-test-encryption-key-with-enough-entropy";

    private static AesEncryptionService CreateEncryptionService()
    {
        var settings = new Dictionary<string, string?> { ["LARI_ENCRYPTION_KEY"] = EncryptionKey };
        return new AesEncryptionService(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Fact]
    public async Task GetClientAsync_WhenModuleDisabled_ThrowsModuleNotEnabledException()
    {
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            new InMemoryModuleEnablementStore(),
            []);

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GetClientAsync_WhenEnabledWithNoTenantConfig_FallsBackToInnerClient()
    {
        var inner = new DefaultChatClientProvider();
        var fallbackClient = new FakeChatClient();
        inner.RegisterClient("openrouter", fallbackClient);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "openrouter", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var provider = new TenantAwareChatClientProvider(
            inner, enablement, [], new InMemoryModuleConfigStore());

        var client = await provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(fallbackClient, client);
    }

    [Fact]
    public async Task GetClientAsync_WhenExplicitProviderIsUnknown_DoesNotUseTheDefaultClient()
    {
        var inner = new DefaultChatClientProvider(new FakeChatClient());
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "removed-provider", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);

        var provider = new TenantAwareChatClientProvider(
            inner, enablement, [], new InMemoryModuleConfigStore());

        var client = await provider.GetClientAsync(
            "removed-provider", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Null(client);
    }

    [Fact]
    public async Task GetClientAsync_WithEncryptedSecretParameter_PassesDecryptedValueToFactory()
    {
        var encryptionService = CreateEncryptionService();
        var (encryptedApiKey, iv) = encryptionService.Encrypt("real-plaintext-api-key");
        var storedValue = iv + "." + encryptedApiKey;

        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "ApiKey", storedValue, IsSecret: true, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "Model", "openrouter/free", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "openrouter", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingChatClientFactory("openrouter");
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            enablement,
            [factory],
            configStore,
            encryptionService);

        await provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(factory.LastConfig);
        Assert.Equal("real-plaintext-api-key", factory.LastConfig!["ApiKey"]);
        Assert.Equal("openrouter/free", factory.LastConfig["Model"]);
    }

    [Fact]
    public async Task GetClientAsync_WithoutEncryptionService_Throws()
    {
        // Fail closed: a stored secret is never handed to a provider as-is when there
        // is no encryption service to decrypt it.
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "ApiKey", "iv123.ciphertext", IsSecret: true, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "openrouter", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingChatClientFactory("openrouter");
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(), enablement, [factory], configStore);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.DoesNotContain("iv123.ciphertext", exception.Message);
        Assert.Null(factory.LastConfig);
    }

    /// <summary>
    /// P1: proves the scenario module configuration precedence exists for —
    /// a host pins a parameter via configuration and the tenant has zero
    /// rows in <see cref="IModuleConfigStore"/> for this module at all.
    /// </summary>
    [Fact]
    public async Task GetClientAsync_WithHostPinnedParameterAndNoTenantConfig_StillBuildsClient()
    {
        var descriptor = new ModuleDescriptor("openrouter", ModuleCategory.ModelProvider, "OpenRouter")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API Key", null, IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Model", "Model", null, IsRequired: true, IsSecret: false)
            ]
        };
        var moduleRegistry = new InMemoryModuleRegistry([descriptor]);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([
                new("Modules:openrouter:ApiKey", "host-pinned-key"),
                new("Modules:openrouter:Model", "openrouter/free")
            ])
            .Build();

        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "openrouter", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingChatClientFactory("openrouter");
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            enablement,
            [factory],
            configStore: null, // no tenant config store at all
            encryptionService: null,
            moduleRegistry,
            configuration);

        await provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("host-pinned-key", factory.LastConfig!["ApiKey"]);
        Assert.Equal("openrouter/free", factory.LastConfig["Model"]);
    }

    [Fact]
    public async Task GetClientAsync_SameTenantAndModule_CachesTheBuiltClient()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "ApiKey", "key", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "openrouter", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingChatClientFactory("openrouter");
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(), enablement, [factory], configStore);

        var first = await provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        var second = await provider.GetClientAsync("openrouter", "tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(first, second);
        Assert.Equal(1, factory.CreateCallCount);
    }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingChatClientFactory(string moduleName) : IChatClientFactory
    {
        public string ModuleName => moduleName;
        public int CreateCallCount { get; private set; }
        public IReadOnlyDictionary<string, string>? LastConfig { get; private set; }

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            CreateCallCount++;
            LastConfig = config;
            return new FakeChatClient();
        }
    }
}
