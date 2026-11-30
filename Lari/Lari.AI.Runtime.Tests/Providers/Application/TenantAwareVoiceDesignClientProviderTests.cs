using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.Application;

public sealed class TenantAwareVoiceDesignClientProviderTests
{
    private const string Module = "voice-design-media";
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task GetClientAsync_WhenModuleDisabled_ThrowsModuleNotEnabledException()
    {
        var provider = new TenantAwareVoiceDesignClientProvider(
            new InMemoryModuleEnablementStore(), [new RecordingFactory()], new InMemoryModuleConfigStore());

        await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
            provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GetClientAsync_WithoutConfiguration_ReturnsNull()
    {
        var (provider, _, _) = await CreateAsync(withConfig: false);

        Assert.Null(await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetClientAsync_WithUnknownModule_ReturnsNull()
    {
        var (provider, _, _) = await CreateAsync();

        Assert.Null(await provider.GetClientAsync("other-module", Tenant, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetClientAsync_WithConfiguration_PassesItToTheFactory()
    {
        var (provider, factory, _) = await CreateAsync();

        var client = await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.NotNull(client);
        Assert.Equal("k1", Assert.Single(factory.Configs)["ApiKey"]);
        Assert.Equal([Module], provider.GetRegisteredClientNames());
    }

    [Fact]
    public async Task GetClientAsync_AfterTheApiKeyChanges_BuildsANewClient()
    {
        var (provider, factory, store) = await CreateAsync();

        await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new ModuleConfigValue(Tenant, Module, "ApiKey", "k2", IsSecret: false, DateTimeOffset.UtcNow, "admin"),
            cancellationToken: TestContext.Current.CancellationToken);
        await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(2, factory.Configs.Count);
        Assert.Equal("k2", factory.Configs[1]["ApiKey"]);
    }

    private static async Task<(TenantAwareVoiceDesignClientProvider Provider, RecordingFactory Factory, InMemoryModuleConfigStore Store)>
        CreateAsync(bool withConfig = true)
    {
        var store = new InMemoryModuleConfigStore();
        if (withConfig)
        {
            await store.UpsertAsync(
                new ModuleConfigValue(Tenant, Module, "ApiKey", "k1", IsSecret: false, DateTimeOffset.UtcNow, "admin"),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, Module, true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var factory = new RecordingFactory();
        return (new TenantAwareVoiceDesignClientProvider(enablement, [factory], store), factory, store);
    }

    private sealed class RecordingFactory : IVoiceDesignClientFactory
    {
        public List<IReadOnlyDictionary<string, string>> Configs { get; } = [];

        public string ModuleName => Module;

        public IVoiceDesignClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Configs.Add(new Dictionary<string, string>(config));
            return new FakeClient();
        }
    }

    private sealed class FakeClient : IVoiceDesignClient
    {
        public Task<VoiceDesignResult> DesignAsync(
            VoiceDesignRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VoiceCreationResult> CreateVoiceAsync(
            VoiceCreationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
