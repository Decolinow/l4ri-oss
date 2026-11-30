using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.Application;

public sealed class TenantAwareImageGenerationClientProviderTests
{
    private const string Module = "pollinations-media";
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task GetClientAsync_AfterTheApiKeyChanges_BuildsANewClient()
    {
        var (provider, factory, configStore) = await CreateAsync("k1");

        var first = await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);
        await Upsert(configStore, "ApiKey", "k2");
        var second = await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(2, factory.Configs.Count);
        Assert.Equal("k1", factory.Configs[0]["ApiKey"]);
        Assert.Equal("k2", factory.Configs[1]["ApiKey"]);
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task GetClientAsync_WithUnchangedConfiguration_ReusesTheClient()
    {
        var (provider, factory, _) = await CreateAsync("k1");

        var first = await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);
        var second = await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.Single(factory.Configs);
        Assert.Same(first, second);
    }

    [Fact]
    public async Task GetClientAsync_PassesTheRealTenantUnderTheReservedKey()
    {
        var (provider, factory, _) = await CreateAsync("k1");

        await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(Tenant, factory.Configs[0][TenantAwareImageGenerationClientProvider.ReservedTenantIdKey]);
        Assert.Equal("k1", factory.Configs[0]["ApiKey"]);
    }

    [Fact]
    public async Task GetClientAsync_ASuppliedTenantIdValueCannotOverrideTheRealTenant()
    {
        var (provider, factory, configStore) = await CreateAsync("k1");
        await Upsert(configStore, "TenantId", "another-tenant");

        await provider.GetClientAsync(Module, Tenant, TestContext.Current.CancellationToken);

        Assert.Equal(Tenant, factory.Configs[0]["TenantId"]);
    }

    private static async Task<(TenantAwareImageGenerationClientProvider Provider, RecordingImageFactory Factory, InMemoryModuleConfigStore Store)>
        CreateAsync(string apiKey)
    {
        var configStore = new InMemoryModuleConfigStore();
        await Upsert(configStore, "ApiKey", apiKey);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, Module, true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var factory = new RecordingImageFactory();
        return (new TenantAwareImageGenerationClientProvider(enablement, [factory], configStore), factory, configStore);
    }

    private static ValueTask Upsert(InMemoryModuleConfigStore store, string name, string value)
        => store.UpsertAsync(
            new ModuleConfigValue(Tenant, Module, name, value, IsSecret: false, DateTimeOffset.UtcNow, "admin"),
            cancellationToken: TestContext.Current.CancellationToken);

    private sealed class RecordingImageFactory : IImageGenerationClientFactory
    {
        public List<IReadOnlyDictionary<string, string>> Configs { get; } = [];

        public string ModuleName => Module;

        public IImageGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Configs.Add(new Dictionary<string, string>(config));
            return new FakeClient();
        }
    }

    private sealed class FakeClient : IImageGenerationClient
    {
        public Task<ImageGenerationResult> GenerateAsync(
            ImageGenerationRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
