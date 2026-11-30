using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Forwards redacted copies of every event to the wrapped sink. The wrapped
/// sink never sees the original event. Failures of redaction itself are
/// swallowed after dropping the event: logging must not throw into callers and
/// an event that could not be scrubbed must not be forwarded.
/// </summary>
public sealed class RedactingSink : ILogEventSink, IDisposable
{
    private readonly ILogEventSink _inner;
    private static readonly long SelfLogIntervalTicks = TimeSpan.FromMinutes(1).Ticks;

    private readonly LogRedactor _redactor;
    private long _lastSelfLogTicks;

    /// <summary>Creates the sink that redacts the events and passes them to <paramref name="inner"/>.</summary>
    public RedactingSink(ILogEventSink inner, LogRedactor redactor)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
    }

    /// <summary>Redacts the event and passes it on. An event that cannot be redacted is dropped.</summary>
    public void Emit(LogEvent logEvent)
    {
        LogEvent redacted;
        try
        {
            redacted = _redactor.Redact(logEvent);
        }
        catch (Exception ex)
        {
            // Counted by exception type only; the event text never reaches a tag or the self log.
            RedactionMetrics.Failed(ex);
            WriteSelfLog(ex);
            return;
        }

        _inner.Emit(redacted);
    }

    private void WriteSelfLog(Exception exception)
    {
        var now = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
        var last = Interlocked.Read(ref _lastSelfLogTicks);
        if (last != 0 && now - last < SelfLogIntervalTicks) return;
        if (Interlocked.CompareExchange(ref _lastSelfLogTicks, now, last) != last) return;

        SelfLog.WriteLine(
            "Log redaction failed ({0}); the event was dropped. Counter lari.logs.redaction.failures tracks the rate.",
            exception.GetType().Name);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        (_inner as IDisposable)?.Dispose();
    }
}
