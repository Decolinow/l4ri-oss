using System.Collections.Concurrent;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// In-memory <see cref="IChannelOutboxStore"/> for tests and single-node
/// hosts, mirroring the <c>channel_message_outbox</c> table shape. Status
/// transitions go through <see cref="OutboxStatusTransition"/> so the
/// monotonic rules are applied everywhere a delivery state is recorded.
/// </summary>
public sealed class InMemoryChannelOutboxStore : IChannelOutboxStore, IWhatsAppContentStore
{
    private readonly ConcurrentDictionary<Guid, ChannelOutboxEntry> _entries = new();

    /// <summary>Snapshot of all entries, in no particular order, for tests and observability.</summary>
    public IReadOnlyCollection<ChannelOutboxEntry> All => _entries.Values.ToArray();

    /// <inheritdoc/>
    public Task<Guid> EnqueueAsync(
        ChannelOutboxEnvelope envelope,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(envelope);

        var id = Guid.CreateVersion7();
        _entries[id] = new ChannelOutboxEntry(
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

        return Task.FromResult(id);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<ChannelOutboxEntry>> GetPendingAsync(
        int maxBatchSize,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var due = _entries.Values
            .Where(entry => OutboxStatusTransition.IsDue(entry, now))
            .OrderBy(entry => entry.CreatedAt)
            .ThenBy(entry => entry.Id)
            .Take(maxBatchSize)
            .ToList();

        return Task.FromResult<IReadOnlyList<ChannelOutboxEntry>>(due);
    }

    /// <inheritdoc/>
    public Task<ChannelOutboxEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _entries.TryGetValue(id, out var entry);
        return Task.FromResult(entry);
    }

    /// <inheritdoc/>
    public Task MarkSendingAsync(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Update(id, entry => entry with
        {
            Status = OutboxEntryStatus.Sending,
            HoldReason = null,
            Attempts = entry.Attempts + 1,
        });
    }

    /// <inheritdoc/>
    public Task MarkAcceptedAsync(
        Guid id,
        string providerMessageId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Update(id, entry => entry with
        {
            Status = OutboxEntryStatus.Accepted,
            ProviderMessageId = providerMessageId,
            SentAt = now,
            NextAttemptAt = null,
            LastError = null,
        });
    }

    /// <inheritdoc/>
    /// <remarks>The retry delay is 2^attempts seconds, with the exponent capped at 10 (about 17 minutes).</remarks>
    public Task MarkSendFailedAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Update(id, entry =>
        {
            var error = BuildError(errorCode, errorDescription);

            if (entry.Attempts >= maxAttempts)
            {
                return entry with
                {
                    Status = OutboxEntryStatus.DeadLetter,
                    LastError = error,
                };
            }

            return entry with
            {
                Status = OutboxEntryStatus.Failed,
                NextAttemptAt = now + BackoffDelay(entry.Attempts),
                LastError = error,
            };
        });
    }

    /// <inheritdoc/>
    public Task MarkDeadLetterAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Update(id, entry => entry with
        {
            Status = OutboxEntryStatus.DeadLetter,
            LastError = BuildError(errorCode, errorDescription),
        });
    }

    /// <inheritdoc/>
    public Task HoldAsync(Guid id, DateTimeOffset nextAttemptAt, string? reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Update(id, entry => entry with
        {
            Status = OutboxEntryStatus.Pending,
            NextAttemptAt = nextAttemptAt,
            HoldReason = reason,
        });
    }

    /// <inheritdoc/>
    public Task RefreshServiceWindowAsync(
        Guid conversationId,
        DateTimeOffset windowExpiresAt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var id in _entries.Keys)
        {
            Update(id, entry => entry.ConversationId != conversationId
                || entry.Status is not (OutboxEntryStatus.Pending or OutboxEntryStatus.Failed)
                    ? entry
                    : entry with
                    {
                        WindowExpiresAt = windowExpiresAt,
                        HoldReason = null,
                        NextAttemptAt = entry.Status == OutboxEntryStatus.Pending ? null : entry.NextAttemptAt,
                    });
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ApplyStatusUpdateAsync(
        ChannelStatusUpdate update,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(update);

        var match = _entries.Values.FirstOrDefault(
            entry => string.Equals(
                entry.ProviderMessageId,
                update.ExternalMessageId,
                StringComparison.Ordinal));
        if (match is null)
        {
            return Task.CompletedTask;
        }

        return Update(match.Id, entry =>
            OutboxStatusTransition.TryApply(entry.Status, update.Status, out var next)
                ? entry with
                {
                    Status = next,
                    LastError = update.Status == ChannelMessageStatus.Failed
                        ? update.ErrorDescription ?? entry.LastError
                        : entry.LastError,
                }
                : entry);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<WhatsAppStoredMessage>> ListBySubjectAsync(
        IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<WhatsAppStoredMessage>>(
            _entries.Values.Where(entry => Belongs(entry, addresses)).Select(Stored).ToArray());

    /// <inheritdoc/>
    public Task<int> EraseSubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken)
        => Task.FromResult(Remove(entry => Belongs(entry, addresses)));

    /// <inheritdoc/>
    public Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
        => Task.FromResult(Remove(entry => entry.CreatedAt < cutoff));

    private int Remove(Func<ChannelOutboxEntry, bool> predicate)
        => _entries.Values.Where(predicate).Count(entry => _entries.TryRemove(entry.Id, out _));

    private static bool Belongs(ChannelOutboxEntry entry, IReadOnlyCollection<WhatsAppSubjectAddress> addresses)
        => addresses.Contains(new WhatsAppSubjectAddress(entry.TenantId, entry.ChannelAccountId, entry.RecipientId.TrimStart('+')));

    private static WhatsAppStoredMessage Stored(ChannelOutboxEntry entry)
        => new("outbound", entry.CreatedAt, entry.ChannelAccountId, entry.RecipientId, JsonSerializer.Serialize(entry.Message));

    // Read-transform-write as a compare-and-swap loop: a concurrent writer (a status webhook while the dispatcher claims
    // the entry) makes the swap fail and the transform run again on the newer value, so no update is lost.
    private Task Update(Guid id, Func<ChannelOutboxEntry, ChannelOutboxEntry> transform)
    {
        while (_entries.TryGetValue(id, out var current))
        {
            if (_entries.TryUpdate(id, transform(current), current))
            {
                break;
            }
        }

        return Task.CompletedTask;
    }

    private static TimeSpan BackoffDelay(int attempts)
        => TimeSpan.FromSeconds(Math.Pow(2, Math.Min(attempts, 10)));

    private static string BuildError(string? errorCode, string errorDescription)
        => string.IsNullOrWhiteSpace(errorCode)
            ? errorDescription
            : $"{errorCode}: {errorDescription}";
}
