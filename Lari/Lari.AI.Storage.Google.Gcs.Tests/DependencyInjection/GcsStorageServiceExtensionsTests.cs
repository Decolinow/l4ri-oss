using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Google.Gcs.Configuration;
using Lari.AI.Storage.Google.Gcs.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Google.Gcs.Tests.DependencyInjection;

public sealed class GcsStorageServiceExtensionsTests
{
    private const string TenantId = "tenant-di-test";

    [Fact]
    public async Task AddLariStorageGcpGcs_RegistersResolverAndProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:storage:gcp-gcs:Bucket"] = "test-bucket",
                ["Modules:storage:Bindings:channel-media"] = "gcp-gcs",
            })
            .Build();
        var enablementStore = new FakeModuleEnablementStore();
        enablementStore.Set(new ModuleEnablementRecord(
            TenantId,
            "gcp-gcs",
            IsEnabled: true,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "test"));

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry>(new FakeModuleRegistry(
                new ModuleDescriptor("gcp-gcs", ModuleCategory.Storage, "Google Cloud Storage")))
            .AddSingleton<IModuleEnablementStore>(enablementStore)
            .AddLariStorageGcpGcs(configuration);

        await using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IObjectStorage>();
        Assert.Equal("gcp-gcs", storage.ProviderName);

        var resolver = provider.GetRequiredService<IStorageUsageResolver>();
        // resolving a usage would verify the layout against the store (marker), which needs a live emulator: check the wiring only
        Assert.NotNull(resolver);
        Assert.Equal(storage.ProviderName, provider.GetRequiredService<IStorageProviderRegistry>().TryGet(storage.ProviderName)!.ProviderName);
    }

    [Fact]
    public void AddLariStorageGcpGcs_EnvironmentKeyFallback_IsReadThroughConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STORAGE_GCP_GCS_BUCKET"] = "env-bucket" })
            .Build();
        var services = new ServiceCollection().AddLariStorageGcpGcs(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<GcsStorageOptions>>();

        Assert.Equal("env-bucket", options.Value.Bucket);
    }

    [Fact]
    public void AddLariStorageGcpGcs_DescriptorParameters_AreAllReadOnlyAndNameTheHostKey()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddLariStorageGcpGcs(configuration).BuildServiceProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>(), d => d.Name == "gcp-gcs");

        Assert.Equal(new[] { "Bucket", "ProjectId", "JsonCredentialsPath", "BasePath" }, descriptor.Parameters.Select(p => p.Name).ToArray());
        Assert.All(descriptor.Parameters, parameter =>
        {
            Assert.True(parameter.IsReadOnly, parameter.Name);
            Assert.Contains($"Modules:storage:gcp-gcs:{parameter.Name}", parameter.Description);
        });
    }
}
