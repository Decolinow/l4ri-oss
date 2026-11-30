using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>
/// Single-instance, in-memory implementation of <see cref="IRagDocumentPreviewCache"/>.
/// Not suitable for multi-replica deployments — a distributed deployment
/// must supply a shared implementation (e.g. Redis) keyed the same way
/// (<c>rag-preview:{tenantId}:{previewId}</c>).
/// Deliberately does not filter by TTL — <see cref="Application.DefaultRagDocumentPreviewService"/>
/// owns expiry so it can tell "never existed" apart from "expired".
/// </summary>
public sealed class InMemoryRagDocumentPreviewCache : IRagDocumentPreviewCache
{
    private readonly ConcurrentDictionary<string, RagDocumentPreviewCacheEntry> _entries = new();

    /// <inheritdoc />
    public ValueTask SetAsync(
        RagDocumentPreviewCacheEntry entry,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(entry);
        _entries[BuildKey(entry.Preview.TenantId, entry.Preview.PreviewId)] = entry;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<RagDocumentPreviewCacheEntry?> GetAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _entries.TryGetValue(BuildKey(tenantId, previewId), out var entry) ? entry : null);
    }

    /// <inheritdoc />
    public ValueTask RemoveAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _entries.TryRemove(BuildKey(tenantId, previewId), out _);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<RagDocumentPreviewCacheEntry?> TakeAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _entries.TryRemove(BuildKey(tenantId, previewId), out var entry) ? entry : null);
    }

    private static string BuildKey(string tenantId, Guid previewId)
        => $"rag-preview:{tenantId.Trim().ToLowerInvariant()}:{previewId:N}";
}
