using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// The <see cref="IStorageUsageResolver"/> that <c>AddWhatsApp</c> registers (with <c>TryAdd</c>) when the host has
/// registered none, so the adapter composes in <c>memory</c> store mode without a storage capability. It resolves nothing:
/// every call throws <see cref="StorageProviderNotConfiguredException"/> with a message that says what to register. Media
/// download is best-effort and keeps the original attachment when storage is not available; <c>StoreMode=blob</c> fails with this
/// message. A host that registers <c>AddLariStorage()</c> (before or after <c>AddWhatsApp</c>) gets its own resolver.
/// </summary>
internal sealed class UnconfiguredStorageUsageResolver : IStorageUsageResolver
{
    public Task<IObjectStorage> ResolveAsync(
        string usage,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new StorageProviderNotConfiguredException(
            usage,
            $"No storage is configured for usage '{usage}'. Register AddLariStorage() and a storage provider " +
            "to let the WhatsApp adapter store inbound media or use StoreMode=blob.");
}
