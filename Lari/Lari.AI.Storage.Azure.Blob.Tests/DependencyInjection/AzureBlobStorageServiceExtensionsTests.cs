using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Azure.Blob.Configuration;
using Lari.AI.Storage.Azure.Blob.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Azure.Blob.Tests.DependencyInjection;

public sealed class AzureBlobStorageServiceExtensionsTests
{
    private const string TenantId = "tenant-di-test";

    [Fact]
    public async Task AddLariStorageAzureBlob_RegistersResolverAndProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:storage:azure-blob:Container"] = "test-container",
                ["Modules:storage:azure-blob:ConnectionString"] = "UseDevelopmentStorage=true", // infra-guard: allow (configuration parsing only)
                ["Modules:storage:Bindings:channel-media"] = "azure-blob",
            })
            .Build();
        var enablementStore = new FakeModuleEnablementStore();
        enablementStore.Set(new ModuleEnablementRecord(
            TenantId,
            "azure-blob",
            IsEnabled: true,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "test"));

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry>(new FakeModuleRegistry(
                new ModuleDescriptor("azure-blob", ModuleCategory.Storage, "Azure Blob Storage")))
            .AddSingleton<IModuleEnablementStore>(enablementStore)
            .AddLariStorageAzureBlob(configuration);

        await using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IObjectStorage>();
        Assert.Equal("azure-blob", storage.ProviderName);

        var resolver = provider.GetRequiredService<IStorageUsageResolver>();
        // resolving a usage would verify the layout against the store (marker), which needs a live emulator: check the wiring only
        Assert.NotNull(resolver);
        Assert.Equal(storage.ProviderName, provider.GetRequiredService<IStorageProviderRegistry>().TryGet(storage.ProviderName)!.ProviderName);
    }

    [Fact]
    public void AddLariStorageAzureBlob_EnvironmentKeyFallback_IsReadThroughConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STORAGE_AZURE_BLOB_CONTAINER"] = "env-container" })
            .Build();
        var services = new ServiceCollection().AddLariStorageAzureBlob(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>();

        Assert.Equal("env-container", options.Value.Container);
    }

    [Fact]
    public void AddLariStorageAzureBlob_DescriptorParameters_AreAllReadOnlyAndNameTheHostKey()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddLariStorageAzureBlob(configuration).BuildServiceProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>(), d => d.Name == "azure-blob");

        Assert.Equal(new[] { "Container", "ConnectionString", "BasePath" }, descriptor.Parameters.Select(p => p.Name).ToArray());
        Assert.All(descriptor.Parameters, parameter =>
        {
            Assert.True(parameter.IsReadOnly, parameter.Name);
            Assert.Contains($"Modules:storage:azure-blob:{parameter.Name}", parameter.Description);
        });
    }
}
