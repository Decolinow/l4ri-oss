namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

/// <summary>
/// Deterministic clock that can be advanced between dispatches. Registers
/// timers created through <see cref="CreateTimer"/> and fires the due ones
/// synchronously when the clock is advanced, so time-based worker behavior
/// (debounce window, agent run timeout) is fully testable without wall time.
/// </summary>
public sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<MutableTimer> _timers = [];
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new MutableTimer(this, callback, state, dueTime, period);
            _timers.Add(timer);
            return timer;
        }
    }

    public void Advance(TimeSpan delta)
    {
        lock (_gate)
        {
            _now += delta;
            foreach (var timer in _timers.ToArray())
            {
                timer.OnNowAdvanced();
            }
        }
    }

    private sealed class MutableTimer : ITimer
    {
        private readonly MutableTimeProvider _provider;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private TimeSpan _period;
        private DateTimeOffset _dueAt;
        private bool _cancelled;

        public MutableTimer(
            MutableTimeProvider provider,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            _provider = provider;
            _callback = callback;
            _state = state;
            _period = period;
            _dueAt = provider._now + (dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : dueTime);
        }

        public void OnNowAdvanced()
        {
            if (_cancelled)
            {
                return;
            }

            if (_provider._now >= _dueAt)
            {
                _callback(_state);

                if (_period == Timeout.InfiniteTimeSpan)
                {
                    _cancelled = true;
                }
                else
                {
                    _dueAt = _provider._now + _period;
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            _dueAt = _provider._now + (dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : dueTime);
            _period = period;
            return true;
        }

        public void Dispose()
        {
            _cancelled = true;
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
