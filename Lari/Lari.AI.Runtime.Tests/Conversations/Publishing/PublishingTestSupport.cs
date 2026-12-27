using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;

namespace Lari.AI.Runtime.Tests.Conversations.Publishing;

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class RecordingSink : ISessionEventSink
{
    private readonly object _gate = new();
    private readonly List<SessionEvent> _events = [];

    public IReadOnlyList<SessionEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return _events.ToArray();
            }
        }
    }

    public ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _events.Add(sessionEvent);
        }

        return ValueTask.CompletedTask;
    }
}

internal sealed class ThrowingSink : ISessionEventSink
{
    public ValueTask PublishAsync(SessionEvent sessionEvent, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("the hub is down");
}
