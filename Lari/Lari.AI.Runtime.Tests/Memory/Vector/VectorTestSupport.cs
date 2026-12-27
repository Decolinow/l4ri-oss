using Moq;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Tests.Memory.Vector;

/// <summary>A clock the test moves by hand.</summary>
internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Embeds every text as a vector of a fixed length and records the model id of each request.</summary>
internal sealed class RecordingEmbeddingGenerator(int length) : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<string?> ModelIds { get; } = [];

    /// <summary>When set the next calls throw it (a provider outage).</summary>
    public Exception? Failure { get; set; }

    public void Dispose()
    {
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        ModelIds.Add(options?.ModelId);
        var vectors = values.Select(_ =>
        {
            var vector = new float[length];
            vector[0] = 1f;
            return new Embedding<float>(vector);
        }).ToList();
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(vectors));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
}

internal sealed class SingleStoreResolver(IVectorStore store) : IVectorStoreResolver
{
    public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(store);
}

/// <summary>A vector store that can be switched to fail every call (the store is down).</summary>
internal sealed class FlakyVectorStore(IVectorStore inner) : IVectorStore
{
    public bool Down { get; set; }

    private void Check()
    {
        if (Down)
        {
            throw new InvalidOperationException("vector store is down");
        }
    }

    public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.UpsertAsync(collectionName, records, cancellationToken);
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.SearchAsync(collectionName, searchParams, cancellationToken);
    }

    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.GetPointsAsync(collectionName, ids, includeVectors, cancellationToken);
    }

    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
        => inner.GetCollectionInfoAsync(collectionName, cancellationToken);

    public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.DeleteAsync(collectionName, id, cancellationToken);
    }

    public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.DeleteByFilterAsync(collectionName, filter, cancellationToken);
    }

    public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
    {
        Check();
        return inner.CreateCollectionAsync(collectionName, dimensions, distance, cancellationToken);
    }

    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        => inner.DeleteCollectionAsync(collectionName, cancellationToken);
}

/// <summary>A budget gate that refuses every call.</summary>
internal sealed class BlockedBudget : IModelCallUsageRecorder
{
    public ValueTask<IAsyncDisposable> BeginCallAsync(EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
        => throw new SupportingCallBlockedException(purpose, "budget used up");

    public ValueTask RecordAsync(EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage, CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;
}

/// <summary>The pieces of a tenant's vector tier wired together over in-memory parts.</summary>
internal sealed class VectorTierHarness
{
    public const string Tenant = "tenant-a";

    public InMemoryVectorStore Store { get; } = new();

    public FlakyVectorStore FlakyStore { get; }

    public RecordingEmbeddingGenerator Generator { get; }

    public InMemoryMemoryEmbeddingStateStore States { get; } = new();

    public InMemoryMemoryPolicyStore Policies { get; } = new();

    public InMemoryMemoryVectorJobStore Jobs { get; } = new();

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero));

    public MemoryEmbeddingProfileResolver Resolver { get; }

    public VectorMemoryBackend Backend { get; }

    public VectorTierHarness(int hostDimensions = 4, int generatorLength = 4, TimeSpan? cacheLifetime = null, IModelCallUsageRecorder? budget = null)
    {
        FlakyStore = new FlakyVectorStore(Store);
        Generator = new RecordingEmbeddingGenerator(generatorLength);
        Resolver = new MemoryEmbeddingProfileResolver(States, Policies, hostDimensions, cacheLifetime: cacheLifetime ?? TimeSpan.FromSeconds(30), clock: Clock);
        Backend = new VectorMemoryBackend(
            FlakyStore,
            new DefaultRagService(FlakyStore, Generator),
            hostDimensions,
            new SingleStoreResolver(FlakyStore),
            new DefaultRagServiceFactory(Generator),
            budget,
            Resolver);
    }

    public Task SetPolicyAsync(MemoryEmbeddingPolicy? embedding)
        => Policies.UpsertAsync(MemoryGovernancePolicy.CreateDefault(Tenant) with { Embedding = embedding }).AsTask();

    public Task SetStateAsync(MemoryEmbeddingProfile? active, MemoryReindexRun? run = null)
        => States.UpsertAsync(new MemoryEmbeddingState(Tenant, active, run, Clock.GetUtcNow())).AsTask();

    public static MemoryReindexRun RunningRun(MemoryEmbeddingProfile target, DateTimeOffset now)
        => new("run-1", MemoryReindexMode.Reindex, target, MemoryReindexState.Running, now, now, "admin");

    public async Task<long> PointsAsync(int generation, string userId = "user-1")
    {
        var name = VectorMemoryBackend.BuildCollectionName(Tenant, generation);
        if (await Store.GetCollectionInfoAsync(name) is not { } info) return 0;
        var probe = new float[info.Dimensions];
        probe[0] = 1f;
        var found = await Store.SearchAsync(name, new VectorSearchParams(
            probe, Limit: 100, MinScore: -1.0, Filter: new Dictionary<string, object> { [MemoryMetadataKeys.UserId] = userId }));
        return found.Count;
    }

    public static UserMemory Memory(string id = "memory-1", string content = "Prefers concise answers.")
        => new(id, content, Tenant, "user-1", "session-1", "run-1", "preference", 4, "Useful later", DateTimeOffset.UtcNow);
}

/// <summary>A mocked vector store that reports every collection as existing, as a store does once a memory was saved.</summary>
internal static class VectorStoreMocks
{
    public static Mock<IVectorStore> WithCollections()
    {
        var store = new Mock<IVectorStore>();
        store
            .Setup(s => s.GetCollectionInfoAsync(
                It.Is<string>(name => name.StartsWith("lari_memory_t_", StringComparison.Ordinal)), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VectorCollectionInfo(1, 1, 1, 4, VectorDistance.Cosine, "green"));
        return store;
    }
}
