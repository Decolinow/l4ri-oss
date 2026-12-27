using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Channels.WhatsApp.Infrastructure.Blob;

/// <summary>
/// Blob-backed <see cref="IChannelOutboxStore"/>, durable across
/// restarts unlike <see cref="InMemoryChannelOutboxStore"/>. Every entry is
/// one blob keyed by its id (<c>whatsapp/outbox/&lt;id:N&gt;.json</c>). Status
/// transitions go through the same <see cref="OutboxStatusTransition"/> the
/// in-memory store uses, so the monotonic rules apply identically.
/// </summary>
/// <remarks>
/// Mutations are serialized by a per-instance lock (see
/// <see cref="BlobWhatsAppWebhookInbox"/> remarks and the channel design notes
/// for the single-writer rationale — <see cref="IObjectStorage"/> has no
/// compare-and-swap primitive). <see cref="GetPendingAsync"/>,
/// <see cref="RefreshServiceWindowAsync"/>, and
/// <see cref="ApplyStatusUpdateAsync"/> list-and-scan every entry under the
/// prefix rather than querying an index, matching <c>IObjectStorage.ListAsync</c>'s
/// best-effort nature; acceptable at WhatsApp outbox volumes, not
/// intended for high-cardinality deployments (those should use the deferred
/// Postgres store instead).
/// </remarks>
public sealed class BlobChannelOutboxStore(WhatsAppBlobStorageAccessor storageAccessor)
    : IChannelOutboxStore, IWhatsAppContentStore
{
    private const string KeyPrefix = "whatsapp/outbox/";

    private readonly WhatsAppBlobStorageAccessor _storageAccessor = storageAccessor;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <inheritdoc/>
    public async Task<Guid> EnqueueAsync(
        ChannelOutboxEnvelope envelope,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var id = Guid.CreateVersion7();
        var entry = new ChannelOutboxEntry(
            id,
            envelope.TenantId,
            envelope.ConversationId,
            envelope.Channel,
            envelope.ChannelAccountId,
            envelope.RecipientId,
            envelope.ReplyToExternalMessageId,
            envelope.Message,
            envelope.WindowExpiresAt,
            OutboxEntryStatus.Pending,
            ProviderMessageId: null,
            Attempts: 0,
            CreatedAt: now,
            NextAttemptAt: null,
            SentAt: null,
            LastError: null);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await SaveAsync(storage, id, entry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }

        return id;
    }

    /// <inheritdoc/>
    /// <remarks>Lists and loads every outbox blob, then filters and sorts in memory.</remarks>
    public async Task<IReadOnlyList<ChannelOutboxEntry>> GetPendingAsync(
        int maxBatchSize,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        var entries = await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false);

        return entries
            .Where(entry => OutboxStatusTransition.IsDue(entry, now))
            .OrderBy(entry => entry.CreatedAt)
            .ThenBy(entry => entry.Id)
            .Take(maxBatchSize)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<ChannelOutboxEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return await LoadAsync(storage, id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes entries that reached <see cref="OutboxEntryStatus.Read"/> and were created before
    /// <paramref name="cutoff"/>. Every other status is kept, because it still drives delivery or is
    /// needed to diagnose a failure. The sweep is outside the store contract's read path.
    /// </summary>
    public async Task<int> PurgeReadEntriesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var expired = (await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false))
                .Where(entry => entry.Status == OutboxEntryStatus.Read && entry.CreatedAt < cutoff)
                .ToArray();
            foreach (var entry in expired)
            {
                await storage.DeleteAsync(BlobKey(entry.Id), cancellationToken).ConfigureAwait(false);
            }

            return expired.Length;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WhatsAppStoredMessage>> ListBySubjectAsync(
        IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);
        return (await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false))
            .Where(entry => Belongs(entry, addresses)).Select(Stored).ToArray();
    }

    /// <inheritdoc/>
    public Task<int> EraseSubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
        => DeleteWhereAsync(entry => Belongs(entry, addresses), cancellationToken);

    /// <inheritdoc/>
    public Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
        => DeleteWhereAsync(entry => entry.CreatedAt < cutoff, cancellationToken);

    private async Task<int> DeleteWhereAsync(Func<ChannelOutboxEntry, bool> predicate, CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var targets = (await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false)).Where(predicate).ToArray();
            foreach (var entry in targets)
            {
                await storage.DeleteAsync(BlobKey(entry.Id), cancellationToken).ConfigureAwait(false);
            }

            return targets.Length;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static bool Belongs(ChannelOutboxEntry entry, IReadOnlyCollection<WhatsAppSubjectAddress> addresses)
        => addresses.Contains(new WhatsAppSubjectAddress(entry.TenantId, entry.ChannelAccountId, entry.RecipientId.TrimStart('+')));

    private static WhatsAppStoredMessage Stored(ChannelOutboxEntry entry)
        => new("outbound", entry.CreatedAt, entry.ChannelAccountId, entry.RecipientId, JsonSerializer.Serialize(entry.Message));

    /// <inheritdoc/>
    public Task MarkSendingAsync(Guid id, CancellationToken cancellationToken)
        => UpdateAsync(id, entry => entry with
        {
            Status = OutboxEntryStatus.Sending,
            HoldReason = null,
            Attempts = entry.Attempts + 1,
        }, cancellationToken);

    /// <inheritdoc/>
    public Task MarkAcceptedAsync(
        Guid id,
        string providerMessageId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
        => UpdateAsync(id, entry => entry with
        {
            Status = OutboxEntryStatus.Accepted,
            ProviderMessageId = providerMessageId,
            SentAt = now,
            NextAttemptAt = null,
            LastError = null,
        }, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>The retry delay is 2^attempts seconds, with the exponent capped at 10 (about 17 minutes).</remarks>
    public Task MarkSendFailedAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken)
        => UpdateAsync(id, entry =>
        {
            var error = BuildError(errorCode, errorDescription);

            if (entry.Attempts >= maxAttempts)
            {
                return entry with { Status = OutboxEntryStatus.DeadLetter, LastError = error };
            }

            return entry with
            {
                Status = OutboxEntryStatus.Failed,
                NextAttemptAt = now + BackoffDelay(entry.Attempts),
                LastError = error,
            };
        }, cancellationToken);

    /// <inheritdoc/>
    public Task MarkDeadLetterAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        CancellationToken cancellationToken)
        => UpdateAsync(id, entry => entry with
        {
            Status = OutboxEntryStatus.DeadLetter,
            LastError = BuildError(errorCode, errorDescription),
        }, cancellationToken);

    /// <inheritdoc/>
    public Task HoldAsync(Guid id, DateTimeOffset nextAttemptAt, string? reason, CancellationToken cancellationToken)
        => UpdateAsync(id, entry => entry with
        {
            Status = OutboxEntryStatus.Pending,
            NextAttemptAt = nextAttemptAt,
            HoldReason = reason,
        }, cancellationToken);

    /// <inheritdoc/>
    public async Task RefreshServiceWindowAsync(
        Guid conversationId,
        DateTimeOffset windowExpiresAt,
        CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (entry.ConversationId != conversationId
                    || entry.Status is not (OutboxEntryStatus.Pending or OutboxEntryStatus.Failed))
                {
                    continue;
                }

                var updated = entry with
                {
                    WindowExpiresAt = windowExpiresAt,
                    HoldReason = null,
                    NextAttemptAt = entry.Status == OutboxEntryStatus.Pending ? null : entry.NextAttemptAt,
                };
                await SaveAsync(storage, entry.Id, updated, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>Finds the entry by scanning all blobs for a matching <c>ProviderMessageId</c>; an update with no match is ignored.</remarks>
    public async Task ApplyStatusUpdateAsync(ChannelStatusUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);

        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await LoadAllAsync(storage, cancellationToken).ConfigureAwait(false);
            var match = entries.FirstOrDefault(entry => string.Equals(
                entry.ProviderMessageId, update.ExternalMessageId, StringComparison.Ordinal));
            if (match is null || !OutboxStatusTransition.TryApply(match.Status, update.Status, out var next))
            {
                return;
            }

            var updated = match with
            {
                Status = next,
                LastError = update.Status == ChannelMessageStatus.Failed
                    ? update.ErrorDescription ?? match.LastError
                    : match.LastError,
            };
            await SaveAsync(storage, match.Id, updated, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task UpdateAsync(
        Guid id,
        Func<ChannelOutboxEntry, ChannelOutboxEntry> transform,
        CancellationToken cancellationToken)
    {
        var storage = await _storageAccessor.ResolveAsync(cancellationToken).ConfigureAwait(false);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await LoadAsync(storage, id, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return;
            }

            await SaveAsync(storage, id, transform(current), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<List<ChannelOutboxEntry>> LoadAllAsync(
        IObjectStorage storage,
        CancellationToken cancellationToken)
    {
        var keys = await storage.ListAsync(KeyPrefix, cancellationToken).ConfigureAwait(false);
        var entries = new List<ChannelOutboxEntry>(keys.Count);
        foreach (var key in keys)
        {
            var stored = await storage.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                continue;
            }

            var entry = JsonSerializer.Deserialize<ChannelOutboxEntry>(stored.Content);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static async Task<ChannelOutboxEntry?> LoadAsync(
        IObjectStorage storage,
        Guid id,
        CancellationToken cancellationToken)
    {
        var stored = await storage.GetAsync(BlobKey(id), cancellationToken).ConfigureAwait(false);
        return stored is null ? null : JsonSerializer.Deserialize<ChannelOutboxEntry>(stored.Content);
    }

    private static Task SaveAsync(
        IObjectStorage storage,
        Guid id,
        ChannelOutboxEntry entry,
        CancellationToken cancellationToken)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(entry);
        return storage.PutAsync(
            new StoredObject(BlobKey(id), content, "application/json", content.Length),
            cancellationToken);
    }

    private static string BlobKey(Guid id) => $"{KeyPrefix}{id:N}.json";

    private static TimeSpan BackoffDelay(int attempts)
        => TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempts, 10)));

    private static string BuildError(string? errorCode, string errorDescription)
        => string.IsNullOrWhiteSpace(errorCode)
            ? errorDescription
            : $"{errorCode}: {errorDescription}";
}
