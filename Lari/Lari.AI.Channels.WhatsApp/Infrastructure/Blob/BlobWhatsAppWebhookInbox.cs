using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Channels.WhatsApp.Infrastructure.Blob;

/// <summary>
/// Blob-backed <see cref="IWhatsAppWebhookInbox"/>/<see cref="IWhatsAppInboxStore"/>, durable across restarts unlike
/// <see cref="InMemoryWhatsAppWebhookInbox"/>. Every payload is one blob keyed
/// by its content hash (<c>whatsapp/inbox/&lt;payloadHash&gt;.json</c>),
/// carrying the same processing state
/// (<c>IsProcessed</c>/<c>ProcessedAt</c>/<c>Attempts</c>/<c>LastError</c>) the
/// in-memory store keeps separately.
/// </summary>
/// <remarks>
/// <b>In-flight claims are process-local, not durable</b>: a claim
/// taken by <see cref="GetUnprocessedAsync"/> lives only in an in-process
/// <see cref="ConcurrentDictionary{TKey,TValue}"/>, exactly like the in-memory
/// store's own claim set. On a crash mid-processing the claim is simply lost
/// — not stranded — because the payload blob itself is untouched (still
/// <c>IsProcessed = false</c>), so the next <see cref="GetUnprocessedAsync"/>
/// call picks it up again, the same "no stranded claims" guarantee added
/// to the in-memory worker. This relies on a single-writer deployment (one
/// worker process claiming from this store); see the channel design notes and
/// <see cref="WhatsAppBlobStorageAccessor"/>. Mutations are serialized by a
/// per-instance lock rather than per-key, since <see cref="IObjectStorage"/>
/// has no compare-and-swap primitive to build a true optimistic-concurrency
/// path on.
/// </remarks>
public sealed class BlobWhatsAppWebhookInbox(WhatsAppBlobStorageAccessor storageAccessor)
    : IWhatsAppWebhookInbox, IWhatsAppInboxStore, IWhatsAppContentStore
{
    private const string KeyPrefix = "whatsapp/inbox/";

    private readonly WhatsAppBlobStorageAccessor _storageAccessor = storageAccessor;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public async Task StoreAsync(
        ReadOnlyMemory<byte> rawBody,
        string signature,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(rawBody.Span)).ToLowerInvariant();
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var key = BlobKey(payloadHash);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await storage.ExistsAsync(key, cancellationToken).ConfigureAwait(false))
            {
                // Idempotent on byte-identical retries, same as the in-memory store's GetOrAdd.
                return;
            }

            var entry = new BlobInboxEntry(
                new StoredWebhook(payloadHash, signature, rawBody.ToArray(), receivedAt),
                IsProcessed: false,
                ProcessedAt: null,
                Attempts: 0,
                LastError: null);
            await SaveAsync(storage, key, entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Reads every inbox blob on each call; claimed payloads are tracked in memory only (see the type remarks).</remarks>
    public async Task<IReadOnlyList<StoredWebhook>> GetUnprocessedAsync(
        int maxBatchSize,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var entries = await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false);

        var batch = entries
            .Where(e => !_inFlight.ContainsKey(e.Webhook.PayloadHash))
            .Where(e => !e.IsProcessed && e.Attempts < maxAttempts)
            .OrderBy(e => e.Webhook.ReceivedAt)
            .Take(maxBatchSize)
            .Select(e => e.Webhook)
            .ToList();

        foreach (var webhook in batch)
        {
            _inFlight.TryAdd(webhook.PayloadHash, 0);
        }

        return batch;
    }

    /// <inheritdoc/>
    public async Task MarkProcessedAsync(string payloadHash, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(
            storage,
            payloadHash,
            entry => entry with { IsProcessed = true, ProcessedAt = DateTimeOffset.UtcNow },
            cancellationToken).ConfigureAwait(false);
        _inFlight.TryRemove(payloadHash, out _);
    }

    /// <inheritdoc/>
    public async Task MarkFailedAsync(string payloadHash, string error, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        await UpdateAsync(
            storage,
            payloadHash,
            entry => entry with { Attempts = entry.Attempts + 1, LastError = error },
            cancellationToken).ConfigureAwait(false);
        _inFlight.TryRemove(payloadHash, out _);
    }

    /// <inheritdoc/>
    public Task ReleaseAsync(string payloadHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _inFlight.TryRemove(payloadHash, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WhatsAppStoredMessage>> ListBySubjectAsync(
        IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return (await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false))
            .SelectMany(e => WhatsAppPayload.Messages(e.Webhook.Payload, e.Webhook.ReceivedAt, addresses))
            .ToArray();
    }

    /// <inheritdoc/>
    public async Task<int> EraseSubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var erased = 0;
            foreach (var entry in await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false))
            {
                var (changed, remaining) = WhatsAppPayload.Remove(entry.Webhook.Payload, addresses);
                if (!changed) continue;
                var key = BlobKey(entry.Webhook.PayloadHash);
                if (remaining is null) await storage.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                else await SaveAsync(storage, key, entry with { Webhook = entry.Webhook with { Payload = remaining } }, cancellationToken).ConfigureAwait(false);
                erased++;
            }

            return erased;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var old = (await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false))
                .Where(e => e.Webhook.ReceivedAt < cutoff).ToArray();
            foreach (var entry in old)
            {
                await storage.DeleteAsync(BlobKey(entry.Webhook.PayloadHash), cancellationToken).ConfigureAwait(false);
            }

            return old.Length;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task UpdateAsync(
        IObjectStorage storage,
        string payloadHash,
        Func<BlobInboxEntry, BlobInboxEntry> transform,
        CancellationToken cancellationToken)
    {
        var key = BlobKey(payloadHash);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(storage, key, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            await SaveAsync(storage, key, transform(current), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<List<BlobInboxEntry>> LoadAllAsync(
        IObjectStorage storage,
        CancellationToken cancellationToken)
    {
        var keys = await storage.ListAsync(KeyPrefix, cancellationToken).ConfigureAwait(false);
        var entries = new List<BlobInboxEntry>(keys.Count);
        foreach (var key in keys)
        {
            var entry = await LoadAsync(storage, key, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static async Task<BlobInboxEntry?> LoadAsync(
        IObjectStorage storage,
        string key,
        CancellationToken cancellationToken)
    {
        var stored = await storage.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return stored is null ? null : JsonSerializer.Deserialize<BlobInboxEntry>(stored.Content);
    }

    private static Task SaveAsync(
        IObjectStorage storage,
        string key,
        BlobInboxEntry entry,
        CancellationToken cancellationToken)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(entry);
        return storage.PutAsync(
            new StoredObject(key, content, "application/json", content.Length),
            cancellationToken);
    }

    private static string BlobKey(string payloadHash) => $"{KeyPrefix}{payloadHash}.json";

    private sealed record BlobInboxEntry(
        StoredWebhook Webhook,
        bool IsProcessed,
        DateTimeOffset? ProcessedAt,
        int Attempts,
        string? LastError);
}
