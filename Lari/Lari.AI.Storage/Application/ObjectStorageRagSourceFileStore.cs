using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

/// <summary>
/// <see cref="IRagSourceFileStore"/> over the provider that <see cref="IStorageUsageResolver"/> selects for the
/// <see cref="StorageUsages.RagSources"/> usage. The key is
/// <c>rag-sources/{tenant}/{collection}/{document}/{revision}</c> and never leaves this class.
/// </summary>
public sealed class ObjectStorageRagSourceFileStore : IRagSourceFileStore
{
    private readonly Func<IStorageUsageResolver> _resolver;

    /// <summary>Creates the store; the resolver is obtained on first use.</summary>
    public ObjectStorageRagSourceFileStore(Func<IStorageUsageResolver> resolver)
        => _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));

    /// <inheritdoc />
    public async Task SaveAsync(
        RagSourceFileKey key,
        Stream content,
        long sizeBytes,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var storage = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        await storage.PutAsync(content, ObjectKey(key), contentType, sizeBytes, null, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(RagSourceFileKey key, CancellationToken cancellationToken = default)
    {
        var storage = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        return await storage.OpenReadAsync(ObjectKey(key), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(RagSourceFileKey key, CancellationToken cancellationToken = default)
    {
        var storage = await ResolveAsync(key, cancellationToken).ConfigureAwait(false);
        await storage.DeleteAsync(ObjectKey(key), cancellationToken).ConfigureAwait(false);
    }

    private Task<IObjectStorage> ResolveAsync(RagSourceFileKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Revision);
        return _resolver().ResolveAsync(StorageUsages.RagSources, key.TenantId, cancellationToken);
    }

    private static string ObjectKey(RagSourceFileKey key)
        => $"{StorageUsages.RagSources}/{StorageTenantSegment.For(key.TenantId)}/{key.CollectionId:N}/{key.DocumentId:N}/{key.Revision}";
}
