using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>A catalog store decorator that takes the module enablement of the tenant into account.</summary>
public sealed class ModuleGatedRagCatalogStore : IRagCatalogStore
{
    private readonly IRagCatalogStore _inner;
    private readonly IModuleRegistry _moduleRegistry;
    private readonly IModuleEnablementStore _enablementStore;

    /// <summary>Creates the store over <paramref name="inner"/>.</summary>
    public ModuleGatedRagCatalogStore(
        IRagCatalogStore inner,
        IModuleRegistry moduleRegistry,
        IModuleEnablementStore enablementStore)
    {
        _inner = inner;
        _moduleRegistry = moduleRegistry;
        _enablementStore = enablementStore;
    }

    /// <inheritdoc />
    public async ValueTask UpsertCollectionAsync(
        RagCollectionRecord collection,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(
            collection.TenantId, cancellationToken);
        await _inner.UpsertCollectionAsync(collection, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<RagCollectionRecord?> GetCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.GetCollectionAsync(id, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.ListCollectionsAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.DeleteCollectionAsync(id, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<RagDocumentRecord?> GetDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.GetDocumentAsync(id, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.ListDocumentsAsync(collectionId, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentSummariesAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.ListDocumentSummariesAsync(collectionId, tenantId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask UpsertDocumentAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(document.TenantId, cancellationToken);
        await _inner.UpsertDocumentAsync(document, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => _inner.DeleteDocumentAsync(id, tenantId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset now,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        return await _inner.TryClaimDocumentAsync(id, tenantId, claimedBy, now, lease, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(
        string tenantId,
        RagDocumentStatus status,
        int limit,
        CancellationToken cancellationToken = default)
        => _inner.ListDocumentsByStatusAsync(tenantId, status, limit, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentCount>> CountDocumentsAsync(CancellationToken cancellationToken = default)
        => _inner.CountDocumentsAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> RenewClaimAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset expiresAt,
        int chunksDone,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        return await _inner.RenewClaimAsync(id, tenantId, claimedBy, expiresAt, chunksDone, cancellationToken);
    }

    private ValueTask GuardVectorStorageEnabledAsync(
        string tenantId,
        CancellationToken cancellationToken)
        => RagModuleGuard.EnsureVectorStorageEnabled(
            _moduleRegistry, _enablementStore, tenantId, cancellationToken);
}
