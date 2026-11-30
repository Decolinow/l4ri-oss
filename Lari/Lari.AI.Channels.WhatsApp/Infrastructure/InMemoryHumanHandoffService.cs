using System.Collections.Concurrent;
using Lari.AI.Channels.Ports;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// In-memory <see cref="IHumanHandoffService"/> for the MVP host: a conversation has a handoff active once
/// <see cref="RequestHandoffAsync"/> is called, which disables automation.
/// <see cref="ResumeAutomationAsync"/> returns it to bot mode. Deterministic
/// and safe for concurrent worker access.
/// </summary>
public sealed class InMemoryHumanHandoffService : IHumanHandoffService
{
    private sealed record HandoffRequest(string Reason, DateTimeOffset OccurredAt);

    private readonly ConcurrentDictionary<Guid, HandoffRequest> _active =
        new();

    /// <summary>Active handoffs keyed by conversation id, for tests/observability.</summary>
    public IReadOnlyCollection<ActiveHandoff> Active
        => _active
            .Select(pair => new ActiveHandoff(
                pair.Key,
                pair.Value.Reason,
                pair.Value.OccurredAt))
            .ToArray();

    /// <inheritdoc/>
    public Task<bool> IsAutomationEnabledAsync(
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(!_active.ContainsKey(conversationId));
    }

    /// <inheritdoc/>
    /// <remarks>Calling it again for an active handoff replaces the stored reason and time. Throws <see cref="ArgumentNullException"/> when <paramref name="reason"/> is null.</remarks>
    public Task RequestHandoffAsync(
        Guid conversationId,
        string reason,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(reason);

        _active[conversationId] = new HandoffRequest(reason, DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ResumeAutomationAsync(
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _active.TryRemove(conversationId, out _);
        return Task.CompletedTask;
    }
}

/// <summary>Snapshot of one active handoff.</summary>
public sealed record ActiveHandoff(
    Guid ConversationId,
    string Reason,
    DateTimeOffset OccurredAt);
