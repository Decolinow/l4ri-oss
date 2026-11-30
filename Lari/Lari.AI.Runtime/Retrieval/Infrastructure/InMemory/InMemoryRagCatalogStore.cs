using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>
/// A retrieval catalog store that keeps collections and documents in memory, for a single process.
/// </summary>
public sealed class InMemoryRagCatalogStore : IRagCatalogStore
{
    private readonly ConcurrentDictionary<Guid, RagCollectionRecord> _collections = [];
    private readonly ConcurrentDictionary<Guid, RagDocumentRecord> _documents = [];
    private readonly object _documentWriteLock = new();

    /// <inheritdoc />
    public ValueTask<RagCollectionRecord?> GetCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _collections.TryGetValue(id, out var collection)
            && HasTenant(collection.TenantId, tenantId)
                ? collection
                : null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<RagCollectionRecord>>(
            _collections.Values
                .Where(collection => HasTenant(collection.TenantId, tenantId))
                .OrderBy(collection => collection.Name)
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask UpsertCollectionAsync(
        RagCollectionRecord collection,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _collections.AddOrUpdate(
            collection.Id,
            collection,
            (_, existing) => HasTenant(existing.TenantId, collection.TenantId)
                ? collection
                : throw new UnauthorizedAccessException("The collection belongs to another tenant and cannot be overwritten."));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_collections.TryGetValue(id, out var collection)
            || !HasTenant(collection.TenantId, tenantId))
        {
            return ValueTask.FromResult(false);
        }

        foreach (var document in _documents.Values.Where(document =>
                     document.CollectionId == id
                     && HasTenant(document.TenantId, tenantId)))
        {
            _documents.TryRemove(document.Id, out _);
        }

        return ValueTask.FromResult(_collections.TryRemove(id, out _));
    }

    /// <inheritdoc />
    public ValueTask<RagDocumentRecord?> GetDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _documents.TryGetValue(id, out var document)
            && HasTenant(document.TenantId, tenantId)
                ? document
                : null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<RagDocumentRecord>>(
            _documents.Values
                .Where(document =>
                    document.CollectionId == collectionId
                    && HasTenant(document.TenantId, tenantId))
                .OrderByDescending(document => document.UpdatedAt)
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask UpsertDocumentAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The unique index of the durable catalogs: one document per (collectionId, contentHash). The check and the write
        // are one step under the lock, so two writers of the same content cannot both succeed.
        lock (_documentWriteLock)
        {
            if (document.ContentHash is { } hash)
            {
                var other = _documents.Values.FirstOrDefault(candidate =>
                    candidate.Id != document.Id
                    && candidate.CollectionId == document.CollectionId
                    && string.Equals(candidate.ContentHash, hash, StringComparison.Ordinal));
                if (other is not null)
                {
                    throw new RagDuplicateDocumentException(
                        document.CollectionId, hash, other.Id, other.Title, other.Status);
                }
            }

            _documents.AddOrUpdate(
                document.Id,
                document,
                (_, existing) => HasTenant(existing.TenantId, document.TenantId)
                    ? document
                    : throw new UnauthorizedAccessException("The document belongs to another tenant and cannot be overwritten."));
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_documents.TryGetValue(id, out var document)
            || !HasTenant(document.TenantId, tenantId))
        {
            return ValueTask.FromResult(false);
        }

        return ValueTask.FromResult(_documents.TryRemove(id, out _));
    }

    /// <inheritdoc />
    public ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset now,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_documents.TryGetValue(id, out var document))
        {
            if (!HasTenant(document.TenantId, tenantId)
                || document.Status != RagDocumentStatus.Processing
                || document.NextAttemptAt > now
                || document.ClaimExpiresAt > now)
            {
                return ValueTask.FromResult<RagDocumentRecord?>(null);
            }

            var claimed = document with { ClaimedBy = claimedBy, ClaimExpiresAt = now + lease };

            // Compare-and-swap against the exact record that was checked: a concurrent claim or write replaces it, the
            // swap fails and the loop re-evaluates the conditions.
            if (_documents.TryUpdate(id, claimed, document))
            {
                return ValueTask.FromResult<RagDocumentRecord?>(claimed);
            }
        }

        return ValueTask.FromResult<RagDocumentRecord?>(null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentCount>> CountDocumentsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<RagDocumentCount>>(
            _documents.Values
                .GroupBy(document => (document.Status, GraphIncomplete: document.Warning == "graph_incomplete"))
                .Select(group => new RagDocumentCount(group.Key.Status, group.Key.GraphIncomplete, group.LongCount()))
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(
        string tenantId,
        RagDocumentStatus status,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<RagDocumentRecord>>(
            _documents.Values
                .Where(document => document.Status == status && HasTenant(document.TenantId, tenantId))
                .OrderBy(document => document.UpdatedAt)
                .Take(Math.Max(0, limit))
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask<bool> RenewClaimAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset expiresAt,
        int chunksDone,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (_documents.TryGetValue(id, out var document))
        {
            if (!HasTenant(document.TenantId, tenantId)
                || document.Status != RagDocumentStatus.Processing
                || !string.Equals(document.ClaimedBy, claimedBy, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(false);
            }

            var renewed = document with { ClaimExpiresAt = expiresAt, ChunksDone = chunksDone };
            if (_documents.TryUpdate(id, renewed, document))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    private static bool HasTenant(string left, string right)
        => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
