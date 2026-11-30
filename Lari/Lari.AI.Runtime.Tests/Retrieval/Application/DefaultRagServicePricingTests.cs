using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
/// default (unpinned) embedding usage carried no
/// module name, so the usage report skipped those records and
/// embedding cost showed $0.00. The RAG service now falls back to the resolved
/// generator's provider name so default usage is attributed and priced.
/// </summary>
public sealed class DefaultRagServicePricingTests
{
    [Fact]
    public async Task IngestAsync_UnpinnedEmbeddingUsage_FallsBackToGeneratorProviderName()
    {
        var tracker = new CapturingTracker();
        var service = new DefaultRagService(
            new FakeVectorStore(),
            new ProviderNameEmbeddingGenerator("openrouter"),
            tracker,
            tenantId: "tenant-1",
            embeddingModuleName: null);

        await service.IngestAsync(
            "coll",
            new[] { new RagDocument("doc-1", "hello world") },
            TestContext.Current.CancellationToken);

        var record = Assert.Single(tracker.Records);
        Assert.Equal(EmbeddingUsagePurpose.RagIngest, record.Purpose);
        Assert.Equal("openrouter", record.ModuleName);
        Assert.Equal("openai/text-embedding-3-small", record.Model);
        Assert.True(record.Tokens > 0);
    }

    [Fact]
    public async Task IngestAsync_PinnedEmbeddingUsage_KeepsPinnedModuleName()
    {
        var tracker = new CapturingTracker();
        var service = new DefaultRagService(
            new FakeVectorStore(),
            new ProviderNameEmbeddingGenerator("openrouter"),
            tracker,
            tenantId: "tenant-1",
            embeddingModuleName: "google");

        await service.IngestAsync(
            "coll",
            new[] { new RagDocument("doc-1", "hello") },
            TestContext.Current.CancellationToken);

        Assert.Equal("google", Assert.Single(tracker.Records).ModuleName);
    }

    private sealed class ProviderNameEmbeddingGenerator(string providerName)
        : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new(providerName);

        public void Dispose() { }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var inputs = values.ToArray();
            return Task.FromResult(
                new GeneratedEmbeddings<Embedding<float>>(
                    inputs.Select(_ =>
                        new Embedding<float>(new float[] { 1f, 0f })
                        {
                            ModelId = "openai/text-embedding-3-small"
                        })
                    .ToList())
                {
                    Usage = new UsageDetails
                    {
                        InputTokenCount = inputs.Length * 5,
                        TotalTokenCount = inputs.Length * 5
                    }
                });
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }

    private sealed class CapturingTracker : IEmbeddingUsageTracker
    {
        public List<EmbeddingUsageRecord> Records { get; } = [];

        public ValueTask TrackAsync(
            EmbeddingUsagePurpose purpose,
            string tenantId,
            int tokens,
            string? moduleName = null,
            string? model = null,
            string? userId = null,
            string? sessionId = null,
            string? runId = null,
            string? agentId = null,
            string? collectionName = null,
            CancellationToken cancellationToken = default,
            bool isEstimated = false)
        {
            Records.Add(new EmbeddingUsageRecord(
                Guid.NewGuid(),
                tenantId,
                purpose,
                tokens,
                UserId: userId,
                SessionId: sessionId,
                RunId: runId,
                AgentId: agentId,
                ModuleName: moduleName,
                Model: model,
                Timestamp: DateTimeOffset.UtcNow,
                Collection: collectionName,
                IsEstimated: isEstimated));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpsertAsync(
            string collectionName,
            IEnumerable<VectorRecord> records,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
            string collectionName,
            VectorSearchParams searchParams,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(
            string collectionName,
            string id,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CreateCollectionAsync(
            string collectionName,
            int dimensions,
            VectorDistance distance = VectorDistance.Cosine,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(
            string collectionName,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
