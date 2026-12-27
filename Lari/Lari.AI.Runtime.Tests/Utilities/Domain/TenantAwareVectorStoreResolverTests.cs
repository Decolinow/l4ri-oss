using System.Diagnostics.Metrics;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// Covers the gap:
/// <c>IActiveVectorStoreProvider</c> was computed but nothing consumed it.
/// <see cref="TenantAwareVectorStoreResolver"/> is the piece that closes it,
/// mirroring <c>TenantAwareChatClientProvider</c>'s resolution shape.
/// </summary>
public sealed class TenantAwareVectorStoreResolverTests
{
    private static readonly AesEncryptionService Encryption = new(
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LARI_ENCRYPTION_KEY"] = "unit-test-encryption-key-with-enough-entropy"
            })
            .Build());

    /// <summary>Stores a secret the way the admin API does: <c>iv.encryptedValue</c>.</summary>
    private static string Sealed(string plainText)
    {
        var (encryptedValue, iv) = Encryption.Encrypt(plainText);
        return iv + "." + encryptedValue;
    }

    [Fact]
    public async Task ResolveAsync_WithAModuleThatDeclaresNoSettings_ReturnsDefaultStore()
    {
        var defaultStore = new TestVectorStore();
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("in-memory-vector"),
            [new RecordingVectorStoreFactory("in-memory-vector")],
            moduleRegistry: new InMemoryModuleRegistry(
                [new ModuleDescriptor("in-memory-vector", ModuleCategory.VectorStorage, "In memory")]));

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(defaultStore, resolved);
    }

    [Theory]
    [InlineData(false, "no_factory")]
    [InlineData(true, "no_config")]
    public async Task ResolveAsync_WhenTheChosenModuleCannotBeBuilt_RefusesAndCountsIt(bool withFactory, string reason)
    {
        var reasons = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "lari.rag.vectorstore.refused")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "reason")
                {
                    lock (reasons)
                    {
                        reasons.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        var defaultStore = new TestVectorStore();
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            withFactory ? [new RecordingVectorStoreFactory("pinecone")] : [],
            new InMemoryModuleConfigStore());

        var refused = await Assert.ThrowsAsync<ModuleNotConfiguredException>(async () =>
            await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("pinecone", refused.ModuleName);
        lock (reasons)
        {
            Assert.Contains(reason, reasons);
        }
    }

    [Fact]
    public async Task ResolveAsync_WithNoActiveModule_ReturnsDefaultStore()
    {
        var defaultStore = new TestVectorStore();
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider(null),
            [],
            new InMemoryModuleConfigStore());

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Same(defaultStore, resolved);
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleButNoConfigValues_DoesNotUseTheDefaultStore()
    {
        var resolver = new TenantAwareVectorStoreResolver(
            new TestVectorStore(),
            new FixedActiveVectorStoreProvider("pinecone"),
            [new RecordingVectorStoreFactory("pinecone")],
            new InMemoryModuleConfigStore());

        await Assert.ThrowsAsync<ModuleNotConfiguredException>(async () =>
            await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleButNoMatchingFactory_DoesNotUseTheDefaultStore()
    {
        var defaultStore = new TestVectorStore();
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "pinecone", "ApiKey", "secret", IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            [], // no factory registered for "pinecone"
            configStore);

        await Assert.ThrowsAsync<ModuleNotConfiguredException>(async () =>
            await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleAndConfig_BuildsAndCachesFromFactory()
    {
        var defaultStore = new TestVectorStore();
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "pinecone", "ApiKey", Sealed("secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingVectorStoreFactory("pinecone");
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            [factory],
            configStore,
            Encryption);

        var first = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);
        var second = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotSame(defaultStore, first);
        Assert.Same(first, second);
        Assert.Equal(1, factory.CreateCallCount);
        Assert.Equal("secret", factory.LastConfig!["ApiKey"]);
    }

    [Fact]
    public async Task ResolveAsync_DifferentTenants_ResolveIndependently()
    {
        var defaultStore = new TestVectorStore();
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "pinecone", "ApiKey", Sealed("a-key"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-b", "pinecone", "ApiKey", Sealed("b-key"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingVectorStoreFactory("pinecone");
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            [factory],
            configStore,
            Encryption);

        var storeA = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);
        var storeB = await resolver.ResolveAsync("tenant-b", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotSame(storeA, storeB);
        Assert.Equal(2, factory.CreateCallCount);
    }

    /// <summary>
    /// R6: secret module-config values are encrypted at rest
    /// (<c>ModulesAdminController.UpdateParameter</c>); this resolver must
    /// hand the factory the decrypted plaintext, not the stored
    /// <c>iv.ciphertext</c> form.
    /// </summary>
    [Fact]
    public async Task ResolveAsync_WithEncryptedSecretParameter_PassesDecryptedValueToFactory()
    {
        var settings = new Dictionary<string, string?>
        {
            ["LARI_ENCRYPTION_KEY"] = "unit-test-encryption-key-with-enough-entropy"
        };
        var encryptionService = new AesEncryptionService(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var (encryptedApiKey, iv) = encryptionService.Encrypt("real-plaintext-api-key");

        var defaultStore = new TestVectorStore();
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "pinecone", "ApiKey", iv + "." + encryptedApiKey, IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingVectorStoreFactory("pinecone");
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            [factory],
            configStore,
            encryptionService);

        await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("real-plaintext-api-key", factory.LastConfig!["ApiKey"]);
    }

    /// <summary>
    /// P4: mirrors the chat-client provider's host-pin test — a host pins a
    /// parameter via configuration and the tenant has zero rows in
    /// <see cref="IModuleConfigStore"/> for this module at all.
    /// </summary>
    [Fact]
    public async Task ResolveAsync_WithHostPinnedParameterAndNoTenantConfig_StillBuildsFromFactory()
    {
        var descriptor = new ModuleDescriptor("pinecone", ModuleCategory.VectorStorage, "Pinecone")
        {
            Parameters = [new ModuleParameterDefinition("ApiKey", "API Key", null, IsRequired: true, IsSecret: true)]
        };
        var moduleRegistry = new InMemoryModuleRegistry([descriptor]);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Modules:pinecone:ApiKey", "host-pinned-key")])
            .Build();

        var defaultStore = new TestVectorStore();
        var factory = new RecordingVectorStoreFactory("pinecone");
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("pinecone"),
            [factory],
            configStore: null,
            encryptionService: null,
            moduleRegistry,
            configuration);

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotSame(defaultStore, resolved);
        Assert.Equal("host-pinned-key", factory.LastConfig!["ApiKey"]);
    }

    /// <summary>
    /// Phase 6.1 (the distribution contract
    /// §3.1): the capability dimension lets the same tenant resolve two
    /// different vector stores — one for "retrieval", one for "memory" — and
    /// each is cached independently (no cross-capability cache collision).
    /// </summary>
    [Fact]
    public async Task ResolveAsync_SameTenantTwoCapabilitiesDifferentModules_ResolvesAndCachesIndependently()
    {
        var defaultStore = new TestVectorStore();
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "qdrant-rag", "ApiKey", Sealed("rag-key"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "qdrant-memory", "ApiKey", Sealed("memory-key"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var ragFactory = new RecordingVectorStoreFactory("qdrant-rag");
        var memoryFactory = new RecordingVectorStoreFactory("qdrant-memory");
        var resolver = new TenantAwareVectorStoreResolver(
            defaultStore,
            new FixedActiveVectorStoreProvider("qdrant-rag", moduleNameForMemory: "qdrant-memory"),
            [ragFactory, memoryFactory],
            configStore,
            Encryption);

        var retrievalStore = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        var memoryStore = await resolver.ResolveAsync("tenant-a", "memory", TestContext.Current.CancellationToken);
        var retrievalAgain = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.NotSame(defaultStore, retrievalStore);
        Assert.NotSame(defaultStore, memoryStore);
        Assert.NotSame(retrievalStore, memoryStore);
        Assert.Same(retrievalStore, retrievalAgain);
        Assert.Equal(1, ragFactory.CreateCallCount);
        Assert.Equal(1, memoryFactory.CreateCallCount);
        Assert.Equal("rag-key", ragFactory.LastConfig!["ApiKey"]);
        Assert.Equal("memory-key", memoryFactory.LastConfig!["ApiKey"]);
    }

    private sealed class FixedActiveVectorStoreProvider(
        string? moduleName,
        string? moduleNameForMemory = null) : IActiveVectorStoreProvider
    {
        public ValueTask<string?> GetActiveVectorStoreAsync(
            string tenantId, string capability, CancellationToken cancellationToken = default)
        {
            var resolved = capability == "memory" && moduleNameForMemory is not null
                ? moduleNameForMemory
                : moduleName;
            return ValueTask.FromResult(resolved);
        }
    }

    private sealed class RecordingVectorStoreFactory(string moduleName) : IVectorStoreFactory
    {
        public string ModuleName => moduleName;
        public int CreateCallCount { get; private set; }
        public IReadOnlyDictionary<string, string>? LastConfig { get; private set; }

        public IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            CreateCallCount++;
            LastConfig = config;
            return new TestVectorStore();
        }
    }
}
