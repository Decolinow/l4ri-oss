using System.Globalization;

namespace Lari.Samples.Common;

/// <summary>
/// A <see cref="TimeProvider"/> whose clock only moves when the sample says so, so printed timestamps and
/// lease expiry are the same on every run. Pass it wherever a library type accepts a <see cref="TimeProvider"/>.
/// </summary>
public sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly bool _manualTimers;
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now;

    /// <summary>The instant every sample starts from: 2026-01-01T00:00:00Z.</summary>
    public static DateTimeOffset DefaultStart { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Creates a clock frozen at <paramref name="start"/> (default <see cref="DefaultStart"/>).</summary>
    /// <param name="start">The first instant.</param>
    /// <param name="manualTimers">
    /// When <c>true</c>, timers created through <see cref="CreateTimer"/> (what <c>CancelAfter(TimeSpan, TimeProvider)</c> and
    /// <c>Task.Delay(TimeSpan, TimeProvider)</c> use) fire only when <see cref="Advance"/> or <see cref="SetUtcNow"/> moves
    /// the clock past their due time, never on wall time. A sample that needs a run to time out uses this, so the outcome
    /// does not depend on how fast the machine is. The default keeps wall-clock timers, as before.
    /// </param>
    public ManualTimeProvider(DateTimeOffset? start = null, bool manualTimers = false)
    {
        _now = start ?? DefaultStart;
        _manualTimers = manualTimers;
    }

    /// <summary>Moves the clock forward and fires the manual timers that fall due.</summary>
    public void Advance(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        lock (_gate)
        {
            _now += by;
        }

        FireDueTimers();
    }

    /// <summary>Sets the clock to an absolute instant and fires the manual timers that fall due.</summary>
    public void SetUtcNow(DateTimeOffset value)
    {
        lock (_gate)
        {
            _now = value;
        }

        FireDueTimers();
    }

    /// <inheritdoc />
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (!_manualTimers)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void FireDueTimers()
    {
        if (!_manualTimers)
        {
            return;
        }

        while (true)
        {
            ManualTimer? due = null;
            lock (_gate)
            {
                foreach (var timer in _timers)
                {
                    if (timer.IsDue(_now))
                    {
                        due = timer;
                        break;
                    }
                }

                due?.Fired(_now);
            }

            if (due is null)
            {
                return;
            }

            // The callback runs outside the lock: it may create timers or move the clock.
            due.Run();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private DateTimeOffset? _due;
        private TimeSpan _period = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    _due = null;
                    owner._timers.Remove(this);
                    return true;
                }

                _due = owner._now + dueTime;
                if (!owner._timers.Contains(this))
                {
                    owner._timers.Add(this);
                }

                return true;
            }
        }

        public bool IsDue(DateTimeOffset now) => _due is { } due && due <= now;

        // Called under the owner's lock: a periodic timer is re-armed, a one-shot timer is disarmed.
        public void Fired(DateTimeOffset now)
        {
            if (_period > TimeSpan.Zero)
            {
                _due = now + _period;
            }
            else
            {
                _due = null;
                owner._timers.Remove(this);
            }
        }

        public void Run() => callback(state);

        public void Dispose()
        {
            lock (owner._gate)
            {
                _due = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <inheritdoc />
    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    /// <inheritdoc />
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

/// <summary>
/// Hands out stable, ordered ids such as <c>run-0001</c>, <c>run-0002</c>, so identifiers can be printed and asserted.
/// Thread safe; each prefix counts on its own.
/// </summary>
public sealed class SequentialIdGenerator
{
    private readonly Dictionary<string, int> _counters = new(StringComparer.Ordinal);

    /// <summary>Returns the next id for <paramref name="prefix"/>, for example <c>doc-0003</c>.</summary>
    public string Next(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        lock (_counters)
        {
            _counters.TryGetValue(prefix, out var current);
            _counters[prefix] = ++current;
            return string.Create(CultureInfo.InvariantCulture, $"{prefix}-{current:D4}");
        }
    }

    /// <summary>Returns the next id as a deterministic <see cref="Guid"/> (the counter in the last bytes).</summary>
    public Guid NextGuid()
    {
        lock (_counters)
        {
            _counters.TryGetValue("\0guid", out var current);
            _counters["\0guid"] = ++current;
            var bytes = new byte[16];
            BitConverter.GetBytes(current).CopyTo(bytes, 12);
            return new Guid(bytes);
        }
    }
}
