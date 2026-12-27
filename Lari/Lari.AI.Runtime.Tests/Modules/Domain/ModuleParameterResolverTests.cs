using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

/// <summary>
/// P1:
/// covers the 3-tier merge — host config (env var/appsettings via
/// <see cref="IConfiguration"/>) beats tenant config
/// (<see cref="IModuleConfigStore"/>) beats the parameter's declared
/// <see cref="ModuleParameterDefinition.DefaultValue"/>.
/// </summary>
public sealed class ModuleParameterResolverTests
{
    private static readonly ModuleDescriptor Descriptor = new(
        "openrouter", ModuleCategory.ModelProvider, "OpenRouter")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API Key", null, IsRequired: true, IsSecret: true),
            new ModuleParameterDefinition("Model", "Model", null, IsRequired: true, IsSecret: false),
            new ModuleParameterDefinition("BaseUrl", "Base URL", null, IsRequired: false, IsSecret: false, DefaultValue: "https://openrouter.ai/api/v1")
        ]
    };

    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] entries)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    [Fact]
    public async Task ResolveAsync_HostConfigValue_WinsOverTenantConfig()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "Model", "tenant-configured-model", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);
        var configuration = BuildConfiguration(("Modules:openrouter:Model", "host-pinned-model"));

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("host-pinned-model", result["Model"]);
    }

    [Fact]
    public async Task ResolveAsync_TenantConfigValue_WinsOverDeclaredDefault()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "BaseUrl", "https://tenant-override.example", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration: null, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("https://tenant-override.example", result["BaseUrl"]);
    }

    [Fact]
    public async Task ResolveAsync_WithNothingConfigured_FallsBackToDeclaredDefault()
    {
        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore: null, configuration: null, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("https://openrouter.ai/api/v1", result["BaseUrl"]);
        Assert.False(result.ContainsKey("ApiKey")); // no default, no DB, no host — omitted entirely
    }

    [Fact]
    public async Task ResolveAsync_HostConfigOnly_NoDbRowsAtAll_StillResolves()
    {
        // The scenario P1 exists for: a host pins ApiKey via env var and the
        // tenant admin never touches the config UI for this module at all —
        // resolution must not require any IModuleConfigStore rows to exist.
        var configuration = BuildConfiguration(("Modules:openrouter:ApiKey", "host-pinned-key"));

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", new InMemoryModuleConfigStore(), configuration, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("host-pinned-key", result["ApiKey"]);
    }

    [Fact]
    public async Task ResolveAsync_DecryptsSecretTenantValues()
    {
        var settings = new Dictionary<string, string?> { ["LARI_ENCRYPTION_KEY"] = "unit-test-encryption-key-with-enough-entropy" };
        var encryptionService = new AesEncryptionService(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var (encrypted, iv) = encryptionService.Encrypt("plaintext-api-key");

        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "ApiKey", iv + "." + encrypted, IsSecret: true, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration: null, encryptionService, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("plaintext-api-key", result["ApiKey"]);
    }

    private static AesEncryptionService CreateEncryption()
        => new(BuildConfiguration(("LARI_ENCRYPTION_KEY", "unit-test-encryption-key-with-enough-entropy")));

    private static AesEncryptionService CreateOtherKeyEncryption()
        => new(BuildConfiguration(("LARI_ENCRYPTION_KEY", "another-key-with-more-than-thirty-two-chars")));

    private static async Task<InMemoryModuleConfigStore> StoreSecretAsync(string storedValue)
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "openrouter", "ApiKey", storedValue, IsSecret: true, DateTimeOffset.UtcNow, "admin"),
            cancellationToken: TestContext.Current.CancellationToken);
        return configStore;
    }

    [Fact]
    public async Task ResolveAsync_WithASecretAndNoEncryptionService_Throws()
    {
        var configStore = await StoreSecretAsync("sk-stored-secret-value");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                Descriptor, "tenant-a", "openrouter", configStore, configuration: null, encryptionService: null,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("openrouter", exception.Message);
        Assert.Contains("ApiKey", exception.Message);
        Assert.DoesNotContain("sk-stored-secret-value", exception.Message);
    }

    [Fact]
    public async Task ResolveAsync_WithAMalformedSecret_Throws()
    {
        var configStore = await StoreSecretAsync("sk-plaintext-without-separator");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                Descriptor, "tenant-a", "openrouter", configStore, configuration: null, CreateEncryption(),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("openrouter", exception.Message);
        Assert.Contains("ApiKey", exception.Message);
        Assert.DoesNotContain("sk-plaintext-without-separator", exception.Message);
    }

    [Fact]
    public async Task ResolveAsync_WithASecretThatCannotBeDecrypted_Throws()
    {
        var (encrypted, iv) = CreateOtherKeyEncryption().Encrypt("sk-secret");
        var configStore = await StoreSecretAsync(iv + "." + encrypted);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                Descriptor, "tenant-a", "openrouter", configStore, configuration: null, CreateEncryption(),
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("openrouter", exception.Message);
        Assert.Contains("ApiKey", exception.Message);
        Assert.DoesNotContain(encrypted, exception.Message);
    }

    [Fact]
    public async Task ResolveAsync_WithAMalformedSecretAndNoDescriptor_Throws()
    {
        var configStore = await StoreSecretAsync("plain-value");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                descriptor: null, "tenant-a", "openrouter", configStore, configuration: null, CreateEncryption(),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_WithPlaintextSecretAndNoOptIn_Throws()
    {
        var configStore = await StoreSecretAsync("sk-plain.with.dots");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                Descriptor, "tenant-a", "openrouter", configStore, BuildConfiguration(), CreateEncryption(),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("sk-plain-no-dots")]
    [InlineData("sk-plain.with.dots")]
    public async Task ResolveAsync_WithAllowPlaintextSecrets_UsesAPlaintextValue(string stored)
    {
        var configStore = await StoreSecretAsync(stored);
        var configuration = BuildConfiguration((ModuleParameterResolver.AllowPlaintextSecretsConfigKey, "true"));

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration, CreateEncryption(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(stored, result["ApiKey"]);
    }

    [Fact]
    public async Task ResolveAsync_WithAllowPlaintextSecrets_StillRefusesCiphertextItCannotDecrypt()
    {
        var (encrypted, iv) = CreateOtherKeyEncryption().Encrypt("sk-secret");
        var configStore = await StoreSecretAsync(iv + "." + encrypted);
        var configuration = BuildConfiguration((ModuleParameterResolver.AllowPlaintextSecretsConfigKey, "true"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ModuleParameterResolver.ResolveAsync(
                Descriptor, "tenant-a", "openrouter", configStore, configuration, CreateEncryption(),
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_WithAnEmptySecret_StaysEmpty()
    {
        var configStore = await StoreSecretAsync("");

        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration: null, encryptionService: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("", result["ApiKey"]);
    }

    [Fact]
    public async Task ReencryptPlaintextAsync_EncryptsPlaintextSecretsAndLeavesTheRestAlone()
    {
        var encryption = CreateEncryption();
        var configStore = new InMemoryModuleConfigStore();
        var now = DateTimeOffset.UtcNow;
        var ct = TestContext.Current.CancellationToken;
        await configStore.UpsertAsync(new ModuleConfigValue("tenant-a", "openrouter", "ApiKey", "sk-plain", IsSecret: true, now, "admin"), ct);
        var (encrypted, iv) = encryption.Encrypt("already-encrypted");
        await configStore.UpsertAsync(new ModuleConfigValue("tenant-a", "openrouter", "Other", iv + "." + encrypted, IsSecret: true, now, "admin"), ct);
        await configStore.UpsertAsync(new ModuleConfigValue("tenant-a", "openrouter", "Model", "plain-model", IsSecret: false, now, "admin"), ct);

        var count = await ModuleSecretMigration.ReencryptPlaintextAsync(
            configStore, encryption, "tenant-a", "openrouter", "migration", ct);

        Assert.Equal(1, count);
        var result = await ModuleParameterResolver.ResolveAsync(
            Descriptor, "tenant-a", "openrouter", configStore, configuration: null, encryption, ct);
        Assert.Equal("sk-plain", result["ApiKey"]);
        Assert.Equal("plain-model", result["Model"]);
        var stored = await configStore.GetAsync("tenant-a", "openrouter", "ApiKey", ct);
        Assert.DoesNotContain("sk-plain", stored!.Value);
        Assert.Equal("migration", stored.UpdatedBy);
    }

    [Fact]
    public async Task ResolveAsync_WithNullDescriptor_FallsBackToRawTenantValues()
    {
        // Defensive path: descriptor unavailable — DB values still resolve
        // (at DB precedence), matching pre-P1 behavior exactly.
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "pinecone", "ApiKey", "raw-value", IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var result = await ModuleParameterResolver.ResolveAsync(
            descriptor: null, "tenant-a", "pinecone", configStore, configuration: null, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("raw-value", result["ApiKey"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsHostPinned_ReflectsWhetherConfigurationHasAValue(bool pinned)
    {
        var configuration = pinned
            ? BuildConfiguration(("Modules:openrouter:ApiKey", "value"))
            : BuildConfiguration();

        Assert.Equal(pinned, ModuleParameterResolver.IsHostPinned("openrouter", "ApiKey", configuration));
    }

    [Fact]
    public void HostConfigKey_UsesTheUnifiedModulesNamingConvention()
    {
        Assert.Equal("Modules:openrouter:ApiKey", ModuleParameterResolver.HostConfigKey("openrouter", "ApiKey"));
    }

    private static readonly ModuleDescriptor StorageLocalDescriptor = new(
        "storage-local", ModuleCategory.Storage, "Local Disk")
    {
        Parameters =
        [
            new ModuleParameterDefinition("RootPath", "Root Path", null, IsRequired: true, IsSecret: false, DefaultValue: "data/storage")
        ]
    };

    [Fact]
    public void AllRequiredParametersHostConfigured_StorageFamilyTwoLevelConfig_ReturnsTrue()
    {
        // the storage family uses the defined two-level namespace
        // Modules:storage:{provider}:{param}; a host pinning RootPath there has
        // opted into the module at the infrastructure level.
        var configuration = BuildConfiguration(("Modules:storage:local:RootPath", "C:\\lari-storage"));

        Assert.True(ModuleParameterResolver.AllRequiredParametersHostConfigured(StorageLocalDescriptor, configuration));
    }

    [Fact]
    public void AllRequiredParametersHostConfigured_StorageFamilyEnvUnderscoreForm_ReturnsTrue()
    {
        // the env fallback maps hyphens to underscores — STORAGE_LOCAL_ROOT_PATH,
        // not STORAGE-LOCAL_ROOT_PATH.
        var configuration = BuildConfiguration(("STORAGE_LOCAL_ROOT_PATH", "/var/lari-storage"));

        Assert.True(ModuleParameterResolver.AllRequiredParametersHostConfigured(StorageLocalDescriptor, configuration));
    }

    [Fact]
    public void AllRequiredParametersHostConfigured_StorageFamilyWithoutHostConfig_ReturnsFalse()
    {
        // No host opt-in signal: the required RootPath only has a declared default,
        // which is explicitly not an operator opt-in — must not auto-enable.
        Assert.False(ModuleParameterResolver.AllRequiredParametersHostConfigured(StorageLocalDescriptor, BuildConfiguration()));
    }

    [Fact]
    public void IsHostPinned_StorageFamilyTwoLevelConfig_ReturnsTrue()
    {
        var configuration = BuildConfiguration(("Modules:storage:local:RootPath", "C:\\lari-storage"));

        Assert.True(ModuleParameterResolver.IsHostPinned("storage-local", "RootPath", configuration));
    }

    [Fact]
    public async Task ResolveAsync_StorageFamilyTwoLevelConfig_HostValueWins()
    {
        var configuration = BuildConfiguration(("Modules:storage:local:RootPath", "C:\\lari-storage"));

        var result = await ModuleParameterResolver.ResolveAsync(
            StorageLocalDescriptor, "tenant-a", "storage-local", new InMemoryModuleConfigStore(), configuration, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("C:\\lari-storage", result["RootPath"]);
    }

    [Fact]
    public async Task ResolveAsync_AReadOnlyParameter_NeverTakesAStoredTenantValue()
    {
        var descriptor = CloudDescriptor("amazon", ("ProfileName", false, false));
        var store = new InMemoryModuleConfigStore();
        await store.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "amazon", "ProfileName", "prod-admin", IsSecret: false, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var result = await ModuleParameterResolver.ResolveAsync(
            descriptor, "tenant-a", "amazon", store, configuration: null, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.ContainsKey("ProfileName"));
    }

    private static ModuleDescriptor CloudDescriptor(string name, params (string Name, bool Required, bool Secret)[] parameters)
        => new(name, ModuleCategory.Storage, name)
        {
            Parameters = parameters
                .Select(p => new ModuleParameterDefinition(p.Name, p.Name, null, p.Required, p.Secret) { IsReadOnly = true })
                .ToArray()
        };

    [Theory]
    [InlineData("aws-s3", "Bucket", "Modules:storage:aws-s3:Bucket")]
    [InlineData("gcp-gcs", "ProjectId", "Modules:storage:gcp-gcs:ProjectId")]
    [InlineData("azure-blob", "Container", "Modules:storage:azure-blob:Container")]
    [InlineData("storage-local", "RootPath", "Modules:storage:local:RootPath")]
    [InlineData("openrouter", "ApiKey", "Modules:openrouter:ApiKey")]
    public void HostConfigKey_MapsStorageProvidersToTheAdapterKey(string module, string parameter, string expected)
    {
        Assert.Equal(expected, ModuleParameterResolver.HostConfigKey(module, parameter));
    }

    [Theory]
    [InlineData("aws-s3", "Bucket", "STORAGE_AWS_S3_BUCKET")]
    [InlineData("aws-s3", "AccessKeyId", "STORAGE_AWS_S3_ACCESS_KEY_ID")]
    [InlineData("gcp-gcs", "JsonCredentialsPath", "STORAGE_GCP_GCS_JSON_CREDENTIALS_PATH")]
    [InlineData("azure-blob", "ConnectionString", "STORAGE_AZURE_BLOB_CONNECTION_STRING")]
    [InlineData("storage-local", "RootPath", "STORAGE_LOCAL_ROOT_PATH")]
    public void IsHostPinned_StorageEnvironmentForm_MatchesWhatTheAdaptersRead(string module, string parameter, string environmentKey)
    {
        var configuration = BuildConfiguration((environmentKey, "value"));

        Assert.True(ModuleParameterResolver.IsHostPinned(module, parameter, configuration));
        Assert.False(ModuleParameterResolver.IsHostPinned(module, parameter, BuildConfiguration()));
    }

    [Fact]
    public void IsHostPinned_AzureBlobCanonicalKey_ReturnsTrue()
    {
        var configuration = BuildConfiguration(("Modules:storage:azure-blob:Container", "c"));

        Assert.True(ModuleParameterResolver.IsHostPinned("azure-blob", "Container", configuration));
        Assert.False(ModuleParameterResolver.IsHostPinned("azure-blob", "ConnectionString", configuration));
    }

    [Fact]
    public void AllRequiredParametersHostConfigured_AzureBlob_NeedsBothRequiredParameters()
    {
        var descriptor = CloudDescriptor("azure-blob", ("Container", true, false), ("ConnectionString", true, true));

        Assert.True(ModuleParameterResolver.AllRequiredParametersHostConfigured(descriptor, BuildConfiguration(
            ("Modules:storage:azure-blob:Container", "c"),
            ("Modules:storage:azure-blob:ConnectionString", "UseDevelopmentStorage=true")))); // infra-guard: allow (configuration parsing only)
        Assert.False(ModuleParameterResolver.AllRequiredParametersHostConfigured(descriptor, BuildConfiguration(
            ("Modules:storage:azure-blob:Container", "c"))));
    }

    [Fact]
    public void AllRequiredParametersHostConfigured_AwsS3BucketFromEnvironmentForm_ReturnsTrue()
    {
        var descriptor = CloudDescriptor("aws-s3", ("Bucket", true, false), ("Region", false, false));

        Assert.True(ModuleParameterResolver.AllRequiredParametersHostConfigured(
            descriptor, BuildConfiguration(("STORAGE_AWS_S3_BUCKET", "b"))));
    }

    [Fact]
    public async Task ResolveAsync_AwsS3HostKey_ShowsTheSameValueForEveryTenantAndIgnoresTenantRows()
    {
        var descriptor = CloudDescriptor("aws-s3", ("Bucket", true, false));
        var configuration = BuildConfiguration(("Modules:storage:aws-s3:Bucket", "host-bucket"));
        var store = new InMemoryModuleConfigStore();
        await store.UpsertAsync(new ModuleConfigValue(
            "tenant-b", "aws-s3", "Bucket", "tenant-bucket", IsSecret: false, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);

        var tenantA = await ModuleParameterResolver.ResolveAsync(
            descriptor, "tenant-a", "aws-s3", store, configuration, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);
        var tenantB = await ModuleParameterResolver.ResolveAsync(
            descriptor, "tenant-b", "aws-s3", store, configuration, encryptionService: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("host-bucket", tenantA["Bucket"]);
        Assert.Equal("host-bucket", tenantB["Bucket"]);
    }
}
