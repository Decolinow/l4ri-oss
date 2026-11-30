using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// A memory store created for one embedding length refuses an embedding of another length with one clear error that
/// names both lengths, instead of the generic "Failed to save memory to backend" wrapper.
/// </summary>
public sealed class MemoryEmbeddingDimensionTests
{
    private const int Expected = 5;
    private const int Actual = 3;

    [Fact]
    public async Task SaveAsync_WithAnEmbeddingOfAnotherLength_NamesTheExpectedAndTheActualDimensions()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = CreateVectorBackend(Expected, Actual);

        var exception = await Assert.ThrowsAsync<EmbeddingDimensionMismatchException>(
            () => backend.SaveAsync(Memory(), ct));

        Assert.Equal(Expected, exception.ExpectedDimensions);
        Assert.Equal(Actual, exception.ActualDimensions);
        Assert.StartsWith("Embedding dimension mismatch:", exception.Message, StringComparison.Ordinal);
        Assert.Contains("expects 5-dimensional vectors", exception.Message, StringComparison.Ordinal);
        Assert.Contains("returned 3", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveAsync_WithAnEmbeddingOfTheConfiguredLength_Succeeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = CreateVectorBackend(Expected, Expected);

        await backend.SaveAsync(Memory(), ct);
    }

    [Fact]
    public async Task CompositeSave_WhenTheVectorTierHasAnotherLength_KeepsTheMemoryAndQueuesADeadJobWithTheCode()
    {
        var ct = TestContext.Current.CancellationToken;
        var fullText = new InMemoryFullTextMemoryBackend();
        var jobs = new Lari.AI.Runtime.Memory.Vector.InMemoryMemoryVectorJobStore();
        var service = await CreateServiceAsync(fullText, CreateVectorBackend(Expected, Actual), jobs);

        var saved = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: ct);

        // A length that does not match is a configuration error: the save succeeds in the full-text tier and the job is dead at once.
        Assert.Single(await fullText.SearchAsync("tenant-a", "user-1", "concise", null, 5, ct));
        var job = Assert.Single(await jobs.ListAsync("tenant-a", null, null, null, 10, 0, ct));
        Assert.Equal(saved.Id, job.MemoryId);
        Assert.Equal(Lari.AI.Core.Memory.Vector.MemoryVectorJobState.Dead, job.State);
        Assert.Equal("dimension_mismatch", job.ErrorCode);
    }

    private static VectorMemoryBackend CreateVectorBackend(int configuredDimensions, int embeddingDimensions)
    {
        var store = new InMemoryVectorStore();
        var factory = new DefaultRagServiceFactory(new FixedLengthEmbeddingGenerator(embeddingDimensions));
        return new VectorMemoryBackend(
            store,
            new DefaultRagService(store, new FixedLengthEmbeddingGenerator(embeddingDimensions)),
            configuredDimensions,
            new SingleStoreResolver(store),
            factory);
    }

    private static async Task<CompositeMemoryService> CreateServiceAsync(
        IMemoryBackend first, IMemoryBackend second, Lari.AI.Core.Memory.Vector.IMemoryVectorJobStore? jobs = null)
    {
        var registry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        return new CompositeMemoryService([first, second], moduleRegistry: registry, moduleEnablementStore: enablement, vectorJobStore: jobs);
    }

    private static UserMemory Memory()
        => new("memory-1", "Prefers concise answers.", "tenant-a", "user-1", "session-1", "run-1", "preference", 4,
            "Useful in future conversations", DateTimeOffset.UtcNow);

    private static SaveMemoryCommand Command()
        => new("Prefers concise answers.", "session-1", "run-1", "preference", 4, "Useful in future conversations");

    private sealed class SingleStoreResolver(IVectorStore store) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(store);
    }

    private sealed class FixedLengthEmbeddingGenerator(int length) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("fixed-length");

        public void Dispose()
        {
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var vectors = values.Select(_ =>
            {
                var vector = new float[length];
                vector[0] = 1f;
                return new Embedding<float>(vector) { ModelId = "fixed-length" };
            }).ToList();
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(vectors));
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }
}
