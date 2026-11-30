using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using Serilog.Events;
using Serilog.Parsing;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

/// <summary>A clock that only moves when the test advances it; timers fire synchronously from <see cref="Advance"/>.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate) return _now;
    }

    public override long TimestampFrequency => 1_000_000;

    public override long GetTimestamp()
    {
        lock (_gate) return (_now - DateTimeOffset.UnixEpoch).Ticks / 10;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        lock (_gate) _timers.Add(timer);
        return timer;
    }

    public int ActiveTimers
    {
        get
        {
            lock (_gate) return _timers.Count(static t => t.IsArmed);
        }
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = _timers.Where(t => t.IsArmed && t.DueAt <= _now).ToList();
        }

        foreach (var timer in due) timer.Fire();
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        private TimeSpan _period;

        public DateTimeOffset DueAt { get; private set; }

        public bool IsArmed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                _period = period;
                IsArmed = dueTime != Timeout.InfiniteTimeSpan;
                DueAt = owner._now + (IsArmed ? dueTime : TimeSpan.Zero);
            }

            return true;
        }

        public void Fire()
        {
            lock (owner._gate)
            {
                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan) DueAt = owner._now + _period;
                else IsArmed = false;
            }

            callback(state);
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                IsArmed = false;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class ScriptedSender : ILokiBatchSender
{
    private readonly Func<int, byte[], CancellationToken, Task<PushResult>> _script;
    private readonly object _gate = new();
    private readonly List<byte[]> _bodies = [];

    public ScriptedSender(Func<int, byte[], CancellationToken, Task<PushResult>>? script = null)
    {
        _script = script ?? ((_, _, _) => Task.FromResult(new PushResult(PushOutcome.Success, 204)));
    }

    public IReadOnlyList<byte[]> Bodies
    {
        get
        {
            lock (_gate) return _bodies.ToArray();
        }
    }

    public int Calls => Bodies.Count;

    public Task<PushResult> SendAsync(byte[] body, CancellationToken cancellationToken)
    {
        int attempt;
        lock (_gate)
        {
            _bodies.Add(body);
            attempt = _bodies.Count;
        }

        return _script(attempt, body, cancellationToken);
    }

    public IEnumerable<string[]> Lines() =>
        Bodies.Select(body => PushPayload.Lines(body).ToArray());
}

internal static class PushPayload
{
    public static IEnumerable<string> Lines(byte[] body)
    {
        using var document = JsonDocument.Parse(body);
        foreach (var stream in document.RootElement.GetProperty("streams").EnumerateArray())
        {
            foreach (var value in stream.GetProperty("values").EnumerateArray())
                yield return value[1].GetString()!;
        }
    }

    public static IEnumerable<string> Messages(byte[] body) =>
        Lines(body).Select(static line => JsonDocument.Parse(line).RootElement.GetProperty("message").GetString()!);
}

internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, Task<HttpResponseMessage>> _respond;
    private readonly object _gate = new();

    public RecordingHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>>? respond = null)
    {
        _respond = respond ?? ((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
    }

    public List<(HttpRequestMessage Request, byte[] Body)> Requests { get; } = [];

    internal static byte[] Gunzip(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var gzip = new System.IO.Compression.GZipStream(input, System.IO.Compression.CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var body = request.Content is not null && request.Content.Headers.ContentEncoding.Contains("gzip") ? Gunzip(raw) : raw;
        int attempt;
        lock (_gate)
        {
            Requests.Add((request, body));
            attempt = Requests.Count;
        }

        return await _respond(request, attempt);
    }
}

internal static class TestEvents
{
    public static readonly DateTimeOffset Start = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

    private static readonly MessageTemplateParser Parser = new();

    public static LogEvent Make(
        string template,
        LogEventLevel level = LogEventLevel.Information,
        DateTimeOffset? timestamp = null,
        Exception? exception = null,
        params (string Name, object? Value)[] properties) =>
        new(
            timestamp ?? Start,
            level,
            exception,
            Parser.Parse(template),
            properties.Select(static p => new LogEventProperty(p.Name, new ScalarValue(p.Value))));

    public static LogEvent WithApp(string message, int index = 0, LogEventLevel level = LogEventLevel.Information) =>
        Make(
            message,
            level,
            Start.AddMilliseconds(index),
            null,
            ("Application", "Lari.AI.Api"));
}

internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached: " + description);
            await Task.Delay(5);
        }
    }

    public static Task TimerAsync(ManualTimeProvider time) =>
        UntilAsync(() => time.ActiveTimers > 0, "a pending timer");
}

internal sealed class MetricCapture : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _totals = [];

    public MetricCapture(Meter meter)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var key = instrument.Name;
            foreach (var tag in tags)
            {
                if (tag.Key == "reason") key += ":" + tag.Value;
            }

            lock (_gate)
            {
                if (instrument.Name.EndsWith("queue_depth", StringComparison.Ordinal)) _totals[key] = value;
                else _totals[key] = _totals.GetValueOrDefault(key) + value;
            }
        });
        _listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            lock (_gate) _totals[instrument.Name] = _totals.GetValueOrDefault(instrument.Name) + 1;
        });
        _listener.Start();
    }

    public void Observe() => _listener.RecordObservableInstruments();

    public string Dump()
    {
        lock (_gate) return string.Join(", ", _totals.Select(p => p.Key + "=" + p.Value));
    }

    public long Total(string name)
    {
        lock (_gate) return _totals.GetValueOrDefault(name);
    }

    /// <summary>Sum of every total whose name starts with the prefix (for example every drop reason).</summary>
    public long SumStartingWith(string prefix)
    {
        lock (_gate) return _totals.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(p => p.Value);
    }

    public void Dispose() => _listener.Dispose();
}

internal sealed class HangingHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}
