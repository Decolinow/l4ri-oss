using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Storage.Domain;

namespace Lari.AI.Channels.WhatsApp.Infrastructure.Blob;

/// <summary>
/// Blob-backed <see cref="IWhatsAppProcessedEventStore"/>, durable
/// across restarts unlike <see cref="InMemoryWhatsAppProcessedEventStore"/>.
/// Event keys
/// contain colons, which <c>storage-local</c> rejects as a filesystem-illegal
/// character, so the blob key is the SHA-256 hex of the event key rather than
/// the key itself. <see cref="TryMarkAsync"/> is atomic only within
/// this process (a global lock serializes the check-then-put) — see
/// <see cref="WhatsAppBlobStorageAccessor"/> and the channel design notes for the
/// single-writer deployment assumption this relies on.
/// </summary>
public sealed class BlobWhatsAppProcessedEventStore(WhatsAppBlobStorageAccessor storageAccessor)
    : IWhatsAppProcessedEventStore
{
    private const string KeyPrefix = "whatsapp/processed-events/";

    private readonly WhatsAppBlobStorageAccessor _storageAccessor = storageAccessor;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> when <paramref name="eventKey"/> is null, empty or whitespace.</remarks>
    public async Task<bool> TryMarkAsync(string eventKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);

        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var key = BlobKey(eventKey);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await storage.ExistsAsync(key, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            var marker = new ProcessedEventMarker(eventKey, DateTimeOffset.UtcNow);
            var content = JsonSerializer.SerializeToUtf8Bytes(marker);
            await storage.PutAsync(
                new StoredObject(key, content, "application/json", content.Length),
                cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> when <paramref name="eventKey"/> is null, empty or whitespace.</remarks>
    public async Task<bool> IsMarkedAsync(string eventKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);

        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return await storage.ExistsAsync(BlobKey(eventKey), cancellationToken).ConfigureAwait(false);
    }

    private static string BlobKey(string eventKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(eventKey))).ToLowerInvariant();
        return $"{KeyPrefix}{hash}.json";
    }

    private sealed record ProcessedEventMarker(string EventKey, DateTimeOffset MarkedAt);
}
