using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// Phase 6.2 (the distribution contract §3.2):
/// <see cref="TenantAwareGraphStoreResolver"/> mirrors
/// <see cref="TenantAwareVectorStoreResolver"/> for GraphStorage — same fallback
/// chain (host config → tenant config → declared default → default handle), same
/// per-(tenant, capability, module) caching, and the capability dimension lets a
/// tenant resolve two different graph clusters for "retrieval" vs "memory".
/// </summary>
public sealed class TenantAwareGraphStoreResolverTests
{
    private static readonly DefaultGraphStoreHandle DefaultHandle = CreateHandle();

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
    public async Task ResolveAsync_WithNoConfigStore_ReturnsDefaultHandle()
    {
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [],
            configStore: null);

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Same(DefaultHandle, resolved);
    }

    [Fact]
    public async Task ResolveAsync_WithNoActiveModule_ReturnsDefaultHandle()
    {
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider(null),
            [],
            new InMemoryModuleConfigStore());

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Same(DefaultHandle, resolved);
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleButNoConfigValues_ReturnsDefaultHandle()
    {
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [new RecordingGraphStoreFactory("neo4j")],
            new InMemoryModuleConfigStore());

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Same(DefaultHandle, resolved);
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleButNoMatchingFactory_ReturnsDefaultHandle()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j", "Password", "secret", IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [],
            configStore);

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Same(DefaultHandle, resolved);
    }

    [Fact]
    public async Task ResolveAsync_WithActiveModuleAndConfig_BuildsAndCachesFromFactory()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j", "Password", Sealed("secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingGraphStoreFactory("neo4j");
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [factory],
            configStore,
            Encryption);

        var first = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        var second = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.NotSame(DefaultHandle, first);
        Assert.Same(first, second);
        Assert.Equal(1, factory.CreateCallCount);
        Assert.Equal("secret", factory.LastConfig!["Password"]);
    }

    [Fact]
    public async Task ResolveAsync_DifferentTenants_ResolveIndependently()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j", "Password", Sealed("a-secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-b", "neo4j", "Password", Sealed("b-secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingGraphStoreFactory("neo4j");
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [factory],
            configStore,
            Encryption);

        var handleA = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        var handleB = await resolver.ResolveAsync("tenant-b", "retrieval", TestContext.Current.CancellationToken);

        Assert.NotSame(handleA, handleB);
        Assert.Equal(2, factory.CreateCallCount);
    }

    /// <summary>
    /// R6: secret module-config values are encrypted at rest; this resolver must
    /// hand the factory the decrypted plaintext, not the stored <c>iv.ciphertext</c> form.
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
        var (encryptedPassword, iv) = encryptionService.Encrypt("real-plaintext-password");

        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j", "Password", iv + "." + encryptedPassword, IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var factory = new RecordingGraphStoreFactory("neo4j");
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [factory],
            configStore,
            encryptionService);

        await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("real-plaintext-password", factory.LastConfig!["Password"]);
    }

    /// <summary>
    /// P4: a host pins a parameter via configuration and the tenant has zero rows
    /// in <see cref="IModuleConfigStore"/> for this module at all.
    /// </summary>
    [Fact]
    public async Task ResolveAsync_WithHostPinnedParameterAndNoTenantConfig_StillBuildsFromFactory()
    {
        var descriptor = new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")
        {
            Parameters = [new ModuleParameterDefinition("Password", "Password", null, IsRequired: true, IsSecret: true)]
        };
        var moduleRegistry = new InMemoryModuleRegistry([descriptor]);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("Modules:neo4j:Password", "host-pinned-password")])
            .Build();

        var factory = new RecordingGraphStoreFactory("neo4j");
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j"),
            [factory],
            configStore: null,
            encryptionService: null,
            moduleRegistry,
            configuration);

        var resolved = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.NotSame(DefaultHandle, resolved);
        Assert.Equal("host-pinned-password", factory.LastConfig!["Password"]);
    }

    /// <summary>
    /// Phase 6.2: the capability dimension lets the same tenant resolve two
    /// different graph clusters — one for "retrieval", one for "memory" — each
    /// cached independently (no cross-capability cache collision).
    /// </summary>
    [Fact]
    public async Task ResolveAsync_SameTenantTwoCapabilitiesDifferentModules_ResolvesAndCachesIndependently()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j-rag", "Password", Sealed("rag-secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-a", "neo4j-memory", "Password", Sealed("memory-secret"), IsSecret: true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        var ragFactory = new RecordingGraphStoreFactory("neo4j-rag");
        var memoryFactory = new RecordingGraphStoreFactory("neo4j-memory");
        var resolver = new TenantAwareGraphStoreResolver(
            DefaultHandle,
            new FixedActiveGraphStoreProvider("neo4j-rag", moduleNameForMemory: "neo4j-memory"),
            [ragFactory, memoryFactory],
            configStore,
            Encryption);

        var retrievalHandle = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        var memoryHandle = await resolver.ResolveAsync("tenant-a", "memory", TestContext.Current.CancellationToken);
        var retrievalAgain = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.NotSame(DefaultHandle, retrievalHandle);
        Assert.NotSame(DefaultHandle, memoryHandle);
        Assert.NotSame(retrievalHandle, memoryHandle);
        Assert.Same(retrievalHandle, retrievalAgain);
        Assert.Equal(1, ragFactory.CreateCallCount);
        Assert.Equal(1, memoryFactory.CreateCallCount);
        Assert.Equal("rag-secret", ragFactory.LastConfig!["Password"]);
        Assert.Equal("memory-secret", memoryFactory.LastConfig!["Password"]);
    }

    private static DefaultGraphStoreHandle CreateHandle()
        => new(new TestGraphDocumentStore(), new TestGraphRetrievalBackend());

    private sealed class FixedActiveGraphStoreProvider(
        string? moduleName,
        string? moduleNameForMemory = null) : IActiveGraphStoreProvider
    {
        public ValueTask<string?> GetActiveGraphStoreAsync(
            string tenantId, string capability, CancellationToken cancellationToken = default)
        {
            var resolved = capability == "memory" && moduleNameForMemory is not null
                ? moduleNameForMemory
                : moduleName;
            return ValueTask.FromResult(resolved);
        }
    }

    private sealed class RecordingGraphStoreFactory(string moduleName) : IGraphStoreFactory
    {
        public string ModuleName => moduleName;
        public int CreateCallCount { get; private set; }
        public IReadOnlyDictionary<string, string>? LastConfig { get; private set; }

        public IGraphStoreHandle CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            CreateCallCount++;
            LastConfig = config;
            return new DefaultGraphStoreHandle(new TestGraphDocumentStore(), new TestGraphRetrievalBackend());
        }
    }

    private sealed class TestGraphDocumentStore : IGraphDocumentStore
    {
        public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

        public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<GraphChunk>> SearchAsync(
            string tenantId, string query, int limit = 10, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphChunk>>([]);

        public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
            string tenantId, string chunkId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>([]);
    }

    private sealed class TestGraphRetrievalBackend : IGraphRetrievalBackend
    {
        public Task<IReadOnlyList<RankedResult>> SearchAsync(
            string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }
}
