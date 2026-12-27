using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>How the host stops while runs are executing (<c>Lari:Runs:ShutdownDrainSeconds</c>).</summary>
public sealed class RunDrainOptions
{
    /// <summary>
    /// How long a stopping host lets the runs it is executing finish before it cancels them. The default, 300 seconds, is the default
    /// maximum duration of a run. <c>0</c> cancels them as soon as the host starts to stop.
    /// </summary>
    public int ShutdownDrainSeconds { get; init; } = 300;

    /// <summary>How long the host waits, after it cancelled the runs that were left, for them to write their end.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Counts the runs a host is executing in the background and tells the entry points that start runs to refuse new ones once the
/// host is stopping. One instance per host, registered by the runtime; the web entry points that start a run in the background take it
/// as an optional dependency.
/// </summary>
public sealed class RunDrainTracker
{
    private readonly CancellationTokenSource _forcedStop = new();
    private int _active;
    private volatile bool _draining;

    /// <summary>True from the moment the host starts to stop: no new run may be accepted.</summary>
    public bool IsDraining => _draining;

    /// <summary>The number of runs being executed now.</summary>
    public int Active => Volatile.Read(ref _active);

    /// <summary>Cancelled when the drain deadline passes; the runs that are still executing receive it as their token.</summary>
    public CancellationToken ForcedStop => _forcedStop.Token;

    /// <summary>Records one run being executed; dispose the result when it ends. A run that is already executing is counted while it drains.</summary>
    public IDisposable Enter()
    {
        Interlocked.Increment(ref _active);
        return new Scope(this);
    }

    /// <summary>Starts refusing new runs.</summary>
    public void BeginDraining() => _draining = true;

    /// <summary>Waits until no run is executing, up to <paramref name="timeout"/>.</summary>
    /// <returns><c>true</c> when the process is idle.</returns>
    public async Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = TimeProvider.System.GetTimestamp() + (long)(timeout.TotalSeconds * TimeProvider.System.TimestampFrequency);
        while (Active > 0)
        {
            if (cancellationToken.IsCancellationRequested || TimeProvider.System.GetTimestamp() >= deadline)
            {
                return false;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return Active == 0;
            }
        }

        return true;
    }

    /// <summary>Cancels the runs that are still executing.</summary>
    public void ForceStop() => _forcedStop.Cancel();

    private sealed class Scope(RunDrainTracker owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._active);
            }
        }
    }
}

/// <summary>
/// On a stop of the host (SIGTERM): refuses new runs at once, waits for the runs being executed to finish for up to
/// <see cref="RunDrainOptions.ShutdownDrainSeconds"/>, then cancels what is left so those runs end as cancelled instead of being
/// cut with the process.
/// </summary>
public sealed class RunDrainService : IHostedService
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly RunDrainOptions _options;
    private readonly RunDrainTracker _tracker;
    private readonly ILogger<RunDrainService> _logger;
    private CancellationTokenRegistration _stopping;

    /// <summary>Creates the service.</summary>
    public RunDrainService(
        IHostApplicationLifetime lifetime,
        RunDrainOptions options,
        ILogger<RunDrainService> logger,
        RunDrainTracker tracker)
    {
        _lifetime = lifetime;
        _options = options;
        _logger = logger;
        _tracker = tracker;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The stop signal arrives before any service is asked to stop: new runs are refused from that moment.
        _stopping = _lifetime.ApplicationStopping.Register(_tracker.BeginDraining);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _tracker.BeginDraining();
        await _stopping.DisposeAsync();

        var active = _tracker.Active;
        if (active == 0)
        {
            return;
        }

        var drain = TimeSpan.FromSeconds(Math.Max(0, _options.ShutdownDrainSeconds));
        _logger.LogInformation("The host is stopping: waiting up to {Seconds} s for {Active} running run(s) to finish.", (int)drain.TotalSeconds, active);
        if (await _tracker.WaitForIdleAsync(drain, cancellationToken))
        {
            _logger.LogInformation("The running runs finished; the host can stop.");
            return;
        }

        _logger.LogWarning("{Active} run(s) did not finish within the drain time of {Seconds} s and are cancelled.", _tracker.Active, (int)drain.TotalSeconds);
        _tracker.ForceStop();
        await _tracker.WaitForIdleAsync(RunDrainOptions.SettleTime, cancellationToken);
    }
}
