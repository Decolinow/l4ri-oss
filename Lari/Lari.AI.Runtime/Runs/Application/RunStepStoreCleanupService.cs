using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Removes completed run-step idempotency rows older than the retention on a schedule, through
/// <see cref="IRunStepIdempotencyStore.RemoveExpiredAsync"/>. A step that was begun and not completed is never removed by
/// the store. Registered only when <c>Runs:StepStore:CleanupEnabled</c> is true.
/// </summary>
public sealed class RunStepStoreCleanupService : BackgroundService
{
    private readonly IRunStepIdempotencyStore _store;
    private readonly RunStepStoreCleanupOptions _options;
    private readonly ILogger<RunStepStoreCleanupService>? _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>Creates the service over the step store with the cleanup options.</summary>
    public RunStepStoreCleanupService(
        IRunStepIdempotencyStore store,
        RunStepStoreCleanupOptions options,
        ILogger<RunStepStoreCleanupService>? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Retention, "The retention must be positive.");
        }

        if (options.Interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Interval, "The interval must be positive.");
        }

        _store = store;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger?.LogWarning(exception, "The run-step retention sweep failed.");
            }

            try
            {
                await Task.Delay(_options.Interval, _timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>Runs one sweep and returns how many steps were removed. Exposed so a test can run exactly one pass.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var completedBefore = _timeProvider.GetUtcNow() - _options.Retention;
        var removed = await _store.RemoveExpiredAsync(completedBefore, cancellationToken).ConfigureAwait(false);
        if (removed > 0)
        {
            _logger?.LogInformation("Removed {Count} completed run steps older than {CompletedBefore:o}.", removed, completedBefore);
        }

        return removed;
    }
}
