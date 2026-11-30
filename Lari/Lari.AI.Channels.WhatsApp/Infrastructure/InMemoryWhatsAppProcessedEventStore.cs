using System.Collections.Concurrent;
using Lari.AI.Channels.WhatsApp.Contracts;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// In-memory <see cref="IWhatsAppProcessedEventStore"/> for tests and
/// single-node hosts. Event keys are retained for the process lifetime; a
/// durable store would persist them per the <c>channel_messages</c> schema.
/// </summary>
public sealed class InMemoryWhatsAppProcessedEventStore : IWhatsAppProcessedEventStore
{
    private readonly ConcurrentDictionary<string, byte> _keys = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public Task<bool> TryMarkAsync(string eventKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_keys.TryAdd(eventKey, 0));
    }

    /// <inheritdoc/>
    public Task<bool> IsMarkedAsync(string eventKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_keys.ContainsKey(eventKey));
    }
}
