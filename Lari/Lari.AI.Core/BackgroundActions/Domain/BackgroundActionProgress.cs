namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// How the body of a background tool tells what it has done so far. The executor opens a scope around the tool call; the tool calls
/// <see cref="ReportAsync"/> and the executor stores the figure on the action (<see cref="BackgroundAction.ProgressPercent"/> and
/// <see cref="BackgroundAction.ProgressMessage"/>) and publishes a <c>BackgroundActionProgress</c> run event, which is what a chat shows
/// as a progress card. Outside a background call (an inline call, a test) reporting does nothing, so a tool may report unconditionally.
/// Provider neutral: nothing here knows what the tool produces.
/// </summary>
public static class BackgroundActionProgress
{
    /// <summary>The longest progress message kept; a longer one is cut.</summary>
    public const int MaxMessageLength = 200;

    private static readonly AsyncLocal<Func<int?, string?, ValueTask>?> Sink = new();

    /// <summary>True inside the scope of a background action's tool call.</summary>
    public static bool IsActive => Sink.Value is not null;

    /// <summary>
    /// Reports progress of the background action the caller runs for: <paramref name="percent"/> from 0 to 100 (clamped) when the tool can
    /// tell it, and a short <paramref name="message"/> naming the step. Both are optional; a call with neither does nothing. The executor
    /// may drop a report that follows another too closely (the latest figure always wins). Never throws for a store failure.
    /// </summary>
    public static ValueTask ReportAsync(int? percent = null, string? message = null)
        => percent is null && string.IsNullOrWhiteSpace(message) || Sink.Value is not { } sink ? ValueTask.CompletedTask : sink(percent, message);

    /// <summary>Opens the scope for the executor; disposing it restores the previous one.</summary>
    public static IDisposable Begin(Func<int?, string?, ValueTask> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var previous = Sink.Value;
        Sink.Value = sink;
        return new Restore(previous);
    }

    private sealed class Restore(Func<int?, string?, ValueTask>? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Sink.Value = previous;
        }
    }
}
