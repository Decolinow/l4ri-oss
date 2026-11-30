using Microsoft.Extensions.Logging;

namespace Lari.Samples.Common;

/// <summary>One captured log line.</summary>
/// <param name="Level">The log level.</param>
/// <param name="Category">The logger category (usually the class name).</param>
/// <param name="Message">The formatted message (the exception type name is appended when there was one).</param>
public sealed record CapturedLog(LogLevel Level, string Category, string Message);

/// <summary>
/// An <see cref="ILoggerProvider"/> that keeps every log line at or above a level in memory, so a test or an example can show that the
/// library logged a warning (for example that a graph search exceeded its budget). Register it with
/// <c>services.AddSingleton&lt;ILoggerProvider&gt;(provider)</c> before <c>AddLariSampleHost</c>.
/// </summary>
public sealed class CapturingLogProvider : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly List<CapturedLog> _lines = [];
    private readonly LogLevel _minimum;

    /// <summary>Creates a provider that keeps lines at <paramref name="minimum"/> or above (default <see cref="LogLevel.Warning"/>).</summary>
    public CapturingLogProvider(LogLevel minimum = LogLevel.Warning) => _minimum = minimum;

    /// <summary>A snapshot of the captured lines, in order.</summary>
    public IReadOnlyList<CapturedLog> Lines
    {
        get
        {
            lock (_gate)
            {
                return _lines.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class Logger(CapturingLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= owner._minimum;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception) + (exception is null ? string.Empty : " " + exception.GetType().Name);
            lock (owner._gate)
            {
                owner._lines.Add(new CapturedLog(logLevel, category, message));
            }
        }
    }
}
