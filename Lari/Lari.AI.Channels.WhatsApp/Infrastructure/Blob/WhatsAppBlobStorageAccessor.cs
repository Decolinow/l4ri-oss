using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure.Blob;

/// <summary>
/// Resolves the <see cref="IObjectStorage"/> provider the blob-backed channel
/// stores persist to, via <see cref="IStorageUsageResolver"/>
/// with usage <c>channel-store</c> and <see cref="WhatsAppOptions.TenantId"/> —
/// the same host-driven, tenant-gated resolution <c>WhatsAppMediaDownloader</c>
/// already uses for <c>channel-media</c>. Resolution is async (it awaits
/// module enablement) but the stores are constructed synchronously by DI, so
/// the resolved provider is cached after the first call instead of being
/// re-resolved on every store operation.
/// </summary>
public sealed class WhatsAppBlobStorageAccessor(
    IStorageUsageResolver storageResolver,
    IOptions<WhatsAppOptions> options)
{
    /// <summary>Storage usage name (<c>channel-store</c>) requested from the resolver.</summary>
    public const string Usage = StorageUsages.ChannelStore;

    private readonly IStorageUsageResolver _storageResolver = storageResolver;
    private readonly IOptions<WhatsAppOptions> _options = options;
    private readonly SemaphoreSlim _resolveLock = new(1, 1);
    private IObjectStorage? _storage;

    /// <summary>Returns the object storage for the configured tenant, resolving it on first use and caching it for later calls.</summary>
    /// <param name="cancellationToken">Token to cancel waiting for the resolution lock or the resolution itself.</param>
    /// <returns>The cached storage provider.</returns>
    public async Task<IObjectStorage> ResolveAsync(CancellationToken cancellationToken)
    {
        if (_storage is not null)
        {
            return _storage;
        }

        await _resolveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _storage ??= await _storageResolver
                .ResolveAsync(Usage, _options.Value.TenantId, cancellationToken)
                .ConfigureAwait(false);
            return _storage;
        }
        finally
        {
            _resolveLock.Release();
        }
    }
}
