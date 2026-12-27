using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Retrieval.Application;

namespace Lari.AI.Distribution.Retrieval.Tests.Infrastructure;

/// <summary>Every name is a collection of the tenants in <see cref="Owners"/>.</summary>
internal sealed class FakeCollectionResolver : IRetrievalCollectionResolver
{
    public HashSet<string> Owners { get; } = ["tenant-a"];
    public string? EmbeddingModuleName { get; set; }
    public string? EmbeddingModel { get; set; }

    public ValueTask<RagCollectionRecord?> ResolveAsync(
        string tenantId, string vectorStoreName, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Owners.Contains(tenantId)
            ? new RagCollectionRecord
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = vectorStoreName,
                VectorStoreName = vectorStoreName,
                EmbeddingDimensions = 2,
                EmbeddingModuleName = EmbeddingModuleName,
                EmbeddingModel = EmbeddingModel,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            }
            : null);
}

/// <summary>Hands out one <see cref="FakeRagService"/> and records what it was asked for.</summary>
internal sealed class FakeRagServiceFactory(FakeRagService service) : IRagServiceFactory
{
    public (string? TenantId, string? Module, string? Model)? LastCreate { get; private set; }

    public IRagService Create(IVectorStore vectorStore) => service;

    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore, string? tenantId, string? embeddingModuleName = null, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IRagService>(service);

    public ValueTask<IRagService> CreateAsync(
        IVectorStore vectorStore,
        string? tenantId,
        string? embeddingModuleName,
        EmbeddingUsagePurposes purposes,
        string? embeddingModelId,
        CancellationToken cancellationToken = default)
    {
        LastCreate = (tenantId, embeddingModuleName, embeddingModelId);
        return ValueTask.FromResult<IRagService>(service);
    }
}
