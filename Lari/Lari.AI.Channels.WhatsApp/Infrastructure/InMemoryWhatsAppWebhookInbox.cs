using System.Collections.Concurrent;
using System.Security.Cryptography;
using Lari.AI.Channels.WhatsApp.Contracts;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// In-memory <see cref="IWhatsAppWebhookInbox"/> and
/// <see cref="IWhatsAppInboxStore"/> for tests and single-node hosts. Mirrors
/// the PostgreSQL inbox semantics (durable persistence, unique payload hash,
/// processing columns) so the webhook contract is exercised identically; the
/// Postgres schema lives in <c>Infrastructure/Schema/</c>.
/// </summary>
public sealed class InMemoryWhatsAppWebhookInbox : IWhatsAppWebhookInbox, IWhatsAppInboxStore, IWhatsAppContentStore
{
    private readonly ConcurrentDictionary<string, StoredWebhook> _byHash =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, ProcessingState> _processing =
        new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, byte> _inFlight =
        new(StringComparer.Ordinal);

    private readonly TimeProvider _clock;

    /// <summary>Creates an inbox that stamps processing times with <see cref="TimeProvider.System"/>.</summary>
    public InMemoryWhatsAppWebhookInbox()
        : this(TimeProvider.System)
    {
    }

    /// <summary>Creates an inbox that stamps processing times with the given clock.</summary>
    /// <param name="clock">Time source used for the processing state timestamps.</param>
    public InMemoryWhatsAppWebhookInbox(TimeProvider clock)
    {
        _clock = clock;
    }

    /// <summary>Snapshot of all stored payloads, for tests and observability.</summary>
    public IReadOnlyCollection<StoredWebhook> All => _byHash.Values.ToArray();

    /// <inheritdoc/>
    public Task StoreAsync(
        ReadOnlyMemory<byte> rawBody,
        string signature,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var payloadHash = Convert.ToHexString(
            SHA256.HashData(rawBody.Span)).ToLowerInvariant();

        _byHash.GetOrAdd(
            payloadHash,
            _ => new StoredWebhook(
                payloadHash,
                signature,
                rawBody.ToArray(),
                receivedAt));

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<StoredWebhook>> GetUnprocessedAsync(
        int maxBatchSize,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var batch = _byHash.Values
            .Where(webhook => !_inFlight.ContainsKey(webhook.PayloadHash))
            .Where(webhook => IsRetryable(webhook.PayloadHash, maxAttempts))
            .OrderBy(webhook => webhook.ReceivedAt)
            .Take(maxBatchSize)
            .ToList();

        foreach (var webhook in batch)
        {
            _inFlight.TryAdd(webhook.PayloadHash, 0);
        }

        return Task.FromResult<IReadOnlyList<StoredWebhook>>(batch);
    }

    /// <inheritdoc/>
    public Task MarkProcessedAsync(string payloadHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _processing[payloadHash] = new ProcessingState(
            IsProcessed: true,
            _clock.GetUtcNow(),
            Attempts: 0,
            LastError: null);
        _inFlight.TryRemove(payloadHash, out _);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task MarkFailedAsync(string payloadHash, string error, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_processing.TryGetValue(payloadHash, out var existing))
        {
            _processing[payloadHash] = existing with
            {
                Attempts = existing.Attempts + 1,
                LastError = error,
            };
        }
        else
        {
            _processing[payloadHash] = new ProcessingState(
                IsProcessed: false,
                _clock.GetUtcNow(),
                Attempts: 1,
                LastError: error);
        }

        _inFlight.TryRemove(payloadHash, out _);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ReleaseAsync(string payloadHash, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _inFlight.TryRemove(payloadHash, out _);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WhatsAppStoredMessage>> ListBySubjectAsync(
        IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<WhatsAppStoredMessage>>(
            _byHash.Values.SelectMany(w => WhatsAppPayload.Messages(w.Payload, w.ReceivedAt, addresses)).ToArray());

    /// <inheritdoc/>
    public Task<int> EraseSubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
    {
        var erased = 0;
        foreach (var webhook in _byHash.Values)
        {
            var (changed, remaining) = WhatsAppPayload.Remove(webhook.Payload, addresses);
            if (!changed) continue;
            if (remaining is null) Forget(webhook.PayloadHash);
            else _byHash[webhook.PayloadHash] = webhook with { Payload = remaining };
            erased++;
        }

        return Task.FromResult(erased);
    }

    /// <inheritdoc/>
    public Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var old = _byHash.Values.Where(webhook => webhook.ReceivedAt < cutoff).ToArray();
        foreach (var webhook in old) Forget(webhook.PayloadHash);
        return Task.FromResult(old.Length);
    }

    private void Forget(string payloadHash)
    {
        _byHash.TryRemove(payloadHash, out _);
        _processing.TryRemove(payloadHash, out _);
        _inFlight.TryRemove(payloadHash, out _);
    }

    private bool IsRetryable(string payloadHash, int maxAttempts)
    {
        if (_processing.TryGetValue(payloadHash, out var state))
        {
            return !state.IsProcessed && state.Attempts < maxAttempts;
        }

        return true;
    }

    private sealed record ProcessingState(
        bool IsProcessed,
        DateTimeOffset ProcessedAt,
        int Attempts,
        string? LastError);
}
