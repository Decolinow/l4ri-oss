using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Storage.Local.Tests.DependencyInjection;

public sealed class LocalStorageServiceExtensionsTests
{
    private const string TenantId = "tenant-di-test";

    [Fact]
    public async Task AddLariStorageLocal_RegistersResolverAndProviderWithoutAnyChannel()
    {
        // storage services must stand alone — Program.cs registers
        // AddLariStorageLocal unconditionally (outside the WhatsApp block), so
        // any storage consumer resolves DI without a channel being enabled.
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry>(new FakeModuleRegistry(
                new ModuleDescriptor("storage-local", ModuleCategory.Storage, "Local Disk")))
            .AddSingleton<IModuleEnablementStore>(new FakeModuleEnablementStore(enabled: true))
            .AddLariStorageLocal(configuration);

        await using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IObjectStorage>();
        Assert.Equal("storage-local", storage.ProviderName);

        var resolver = provider.GetRequiredService<IStorageUsageResolver>();
        var resolved = await resolver.ResolveAsync("channel-media", TenantId, TestContext.Current.CancellationToken);
        Assert.Equal(storage.ProviderName, resolved.ProviderName); // a layered view of the same provider
    }

    [Fact]
    public async Task AddLariStorageLocal_DisabledProvider_GatesResolution()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry>(new FakeModuleRegistry(
                new ModuleDescriptor("storage-local", ModuleCategory.Storage, "Local Disk")))
            .AddSingleton<IModuleEnablementStore>(new FakeModuleEnablementStore(enabled: false))
            .AddLariStorageLocal(configuration);

        await using var provider = services.BuildServiceProvider();

        var resolver = provider.GetRequiredService<IStorageUsageResolver>();
        await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => resolver.ResolveAsync("channel-media", TenantId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void AddLariStorageLocal_DescriptorParameters_AreAllReadOnlyAndNameTheHostKey()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddLariStorageLocal(configuration).BuildServiceProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>(), d => d.Name == "storage-local");

        var parameter = Assert.Single(descriptor.Parameters, p => p.Name == "RootPath");
        var basePath = Assert.Single(descriptor.Parameters, p => p.Name == "BasePath");
        Assert.True(basePath.IsReadOnly);
        Assert.Contains("Modules:storage:local:BasePath", basePath.Description);
        Assert.Equal("RootPath", parameter.Name);
        Assert.True(parameter.IsReadOnly);
        Assert.Contains("Modules:storage:local:RootPath", parameter.Description);
        Assert.Equal("data/storage", parameter.DefaultValue);
    }

    [Fact]
    public void AddLariStorageLocal_RootPath_IsReadFromTheHostKeyThroughConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STORAGE_LOCAL_ROOT_PATH"] = "/srv/lari-env" })
            .Build();
        using var provider = new ServiceCollection().AddLariStorageLocal(configuration).BuildServiceProvider();

        Assert.Equal("/srv/lari-env",
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Lari.AI.Storage.Local.Configuration.LocalStorageOptions>>().Value.RootPath);
    }

    private sealed class FakeModuleRegistry(params ModuleDescriptor[] descriptors) : IModuleRegistry
    {
        private readonly IReadOnlyList<ModuleDescriptor> _descriptors = descriptors;

        public IReadOnlyList<ModuleDescriptor> ListRegistered() => _descriptors;
    }

    private sealed class FakeModuleEnablementStore(bool enabled) : IModuleEnablementStore
    {
        public ValueTask<ModuleEnablementRecord> GetAsync(
            string tenantId,
            string moduleName,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new ModuleEnablementRecord(
                tenantId, moduleName, enabled, DateTimeOffset.UtcNow, "test"));

        public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(
            string tenantId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ModuleEnablementRecord>>([]);

        public ValueTask UpsertAsync(
            ModuleEnablementRecord record,
            CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }
}
