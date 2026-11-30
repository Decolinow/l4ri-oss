using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers.Application;

public sealed class ModuleResolutionCacheTtlTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task EmbeddingProvider_ConfigChange_TakesEffectAfterTheTtlButNotBefore()
    {
        var (store, clock, factory, provider) = CreateEmbedding();
        await Put(store, "Model", "model-a");

        var first = await Resolve(provider);
        await Put(store, "Model", "model-b");

        clock.Advance(Ttl - TimeSpan.FromSeconds(1));
        var beforeTtl = await Resolve(provider);

        clock.Advance(TimeSpan.FromSeconds(2));
        var afterTtl = await Resolve(provider);

        Assert.Same(first, beforeTtl);
        Assert.NotSame(first, afterTtl);
        Assert.Equal(2, factory.CreateCallCount);
        Assert.Equal("model-b", factory.LastConfig!["Model"]);
    }

    [Fact]
    public async Task EmbeddingProvider_WithinTheTtl_DoesNotReadTheConfigStoreAgain()
    {
        var (store, _, factory, provider) = CreateEmbedding();
        await Put(store, "Model", "model-a");

        await Resolve(provider);
        var readsAfterFirst = store.Reads;
        for (var i = 0; i < 5; i++)
        {
            await Resolve(provider);
        }

        Assert.True(readsAfterFirst > 0);
        Assert.Equal(readsAfterFirst, store.Reads);
        Assert.Equal(1, factory.CreateCallCount);
    }

    [Fact]
    public async Task EmbeddingProvider_AfterTheTtlWithUnchangedConfig_KeepsTheGeneratorAndRestartsTheTtl()
    {
        var (store, clock, factory, provider) = CreateEmbedding();
        await Put(store, "Model", "model-a");

        var first = await Resolve(provider);
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var second = await Resolve(provider);
        var readsAfterRefresh = store.Reads;
        clock.Advance(Ttl - TimeSpan.FromSeconds(1));
        var third = await Resolve(provider);

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(1, factory.CreateCallCount);
        Assert.Equal(readsAfterRefresh, store.Reads);
    }

    [Fact]
    public async Task EmbeddingProvider_ConfiguredTtl_IsHonoured()
    {
        var store = new CountingConfigStore();
        var clock = new ManualClock();
        var factory = new CountingEmbeddingFactory();
        var provider = new TenantAwareEmbeddingGeneratorProvider(
            new StubGenerator(), [factory], configStore: store, cacheTtl: TimeSpan.FromSeconds(5), clock: clock);
        await Put(store, "Model", "model-a");

        await Resolve(provider);
        await Put(store, "Model", "model-b");
        clock.Advance(TimeSpan.FromSeconds(6));
        await Resolve(provider);

        Assert.Equal(2, factory.CreateCallCount);
    }

    [Fact]
    public async Task VectorStoreResolver_ConfigChange_TakesEffectAfterTheTtlButNotBefore()
    {
        var store = new CountingConfigStore();
        var clock = new ManualClock();
        var factory = new CountingVectorStoreFactory();
        var resolver = new TenantAwareVectorStoreResolver(
            new TestVectorStore(),
            new FixedActiveProvider(),
            [factory],
            store,
            clock: clock);
        await Put(store, "Endpoint", "https://a", "pinecone");

        var first = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        await Put(store, "Endpoint", "https://b", "pinecone");
        var beforeTtl = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);
        clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var afterTtl = await resolver.ResolveAsync("tenant-a", "retrieval", TestContext.Current.CancellationToken);

        Assert.Same(first, beforeTtl);
        Assert.NotSame(first, afterTtl);
        Assert.Equal(2, factory.CreateCallCount);
    }

    private static (CountingConfigStore Store, ManualClock Clock, CountingEmbeddingFactory Factory, TenantAwareEmbeddingGeneratorProvider Provider)
        CreateEmbedding()
    {
        var store = new CountingConfigStore();
        var clock = new ManualClock();
        var factory = new CountingEmbeddingFactory();
        var provider = new TenantAwareEmbeddingGeneratorProvider(
            new StubGenerator(), [factory], configStore: store, clock: clock);
        return (store, clock, factory, provider);
    }

    private static async Task<IEmbeddingGenerator<string, Embedding<float>>> Resolve(TenantAwareEmbeddingGeneratorProvider provider)
        => await provider.GetGeneratorAsync("openrouter", "tenant-a", TestContext.Current.CancellationToken);

    private static ValueTask Put(CountingConfigStore store, string name, string value, string module = "openrouter")
        => store.UpsertAsync(new ModuleConfigValue("tenant-a", module, name, value, IsSecret: false, DateTimeOffset.UtcNow, "test"));

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CountingConfigStore : IModuleConfigStore
    {
        private readonly InMemoryModuleConfigStore _inner = new();

        public int Reads { get; private set; }

        public ValueTask<ModuleConfigValue?> GetAsync(string tenantId, string moduleName, string parameterName, CancellationToken cancellationToken = default)
        {
            Reads++;
            return _inner.GetAsync(tenantId, moduleName, parameterName, cancellationToken);
        }

        public ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
        {
            Reads++;
            return _inner.ListAsync(tenantId, moduleName, cancellationToken);
        }

        public ValueTask UpsertAsync(ModuleConfigValue value, CancellationToken cancellationToken = default)
            => _inner.UpsertAsync(value, cancellationToken);
    }

    private sealed class FixedActiveProvider : IActiveVectorStoreProvider
    {
        public ValueTask<string?> GetActiveVectorStoreAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>("pinecone");
    }

    private sealed class CountingEmbeddingFactory : IEmbeddingGeneratorFactory
    {
        public string ModuleName => "openrouter";

        public int CreateCallCount { get; private set; }

        public IReadOnlyDictionary<string, string>? LastConfig { get; private set; }

        public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            CreateCallCount++;
            LastConfig = config;
            return new StubGenerator();
        }
    }

    private sealed class CountingVectorStoreFactory : IVectorStoreFactory
    {
        public string ModuleName => "pinecone";

        public int CreateCallCount { get; private set; }

        public IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            CreateCallCount++;
            return new TestVectorStore();
        }
    }

    private sealed class StubGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata { get; } = new("stub");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>());

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
