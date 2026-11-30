using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Aws.S3.Configuration;
using Lari.AI.Storage.Aws.S3.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Storage.Aws.S3.Tests.DependencyInjection;

public sealed class AwsS3StorageServiceExtensionsTests
{
    private const string TenantId = "tenant-di-test";

    [Fact]
    public async Task AddLariStorageAwsS3_RegistersResolverAndProvider()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:storage:aws-s3:Bucket"] = "test-bucket",
                ["Modules:storage:aws-s3:ServiceUrl"] = "http://127.0.0.1:9",
                ["Modules:storage:aws-s3:AccessKeyId"] = "x",
                ["Modules:storage:aws-s3:SecretAccessKey"] = "y",
                ["Modules:storage:Bindings:channel-media"] = "aws-s3",
            })
            .Build();
        var enablementStore = new FakeModuleEnablementStore();
        enablementStore.Set(new ModuleEnablementRecord(
            TenantId,
            "aws-s3",
            IsEnabled: true,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "test"));

        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton<IModuleRegistry>(new FakeModuleRegistry(
                new ModuleDescriptor("aws-s3", ModuleCategory.Storage, "Amazon S3")))
            .AddSingleton<IModuleEnablementStore>(enablementStore)
            .AddLariStorageAwsS3(configuration);

        await using var provider = services.BuildServiceProvider();

        var storage = provider.GetRequiredService<IObjectStorage>();
        Assert.Equal("aws-s3", storage.ProviderName);

        var resolver = provider.GetRequiredService<IStorageUsageResolver>();
        // resolving a usage would verify the layout against the store (marker), which needs a live emulator: check the wiring only
        Assert.NotNull(resolver);
        Assert.Equal(storage.ProviderName, provider.GetRequiredService<IStorageProviderRegistry>().TryGet(storage.ProviderName)!.ProviderName);
    }

    [Fact]
    public void AddLariStorageAwsS3_EnvironmentKeyFallback_IsReadThroughConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["STORAGE_AWS_S3_BUCKET"] = "env-bucket" })
            .Build();
        var services = new ServiceCollection().AddLariStorageAwsS3(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AwsS3StorageOptions>>();

        Assert.Equal("env-bucket", options.Value.Bucket);
    }

    [Fact]
    public void AddLariStorageAwsS3_DescriptorParameters_AreAllReadOnlyAndNameTheHostKey()
    {
        var configuration = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddLariStorageAwsS3(configuration).BuildServiceProvider();

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>(), d => d.Name == "aws-s3");

        Assert.Equal(new[] { "Bucket", "Region", "AccessKeyId", "SecretAccessKey", "ServiceUrl", "ForcePathStyle", "BasePath" }, descriptor.Parameters.Select(p => p.Name).ToArray());
        Assert.All(descriptor.Parameters, parameter =>
        {
            Assert.True(parameter.IsReadOnly, parameter.Name);
            Assert.Contains($"Modules:storage:aws-s3:{parameter.Name}", parameter.Description);
        });
    }
}
