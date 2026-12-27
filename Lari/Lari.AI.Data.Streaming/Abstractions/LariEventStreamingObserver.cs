using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Observes the event bus and routes events to configured sinks. When the bus has a partitioned feed
/// (<see cref="IRunEventFeed"/>) every replica reads the partitions it can lease, so each event is routed once across the replicas
/// and the events of one run stay in order (<see cref="FeedPartitionSupervisor"/>); otherwise it subscribes to the bus.
/// </summary>
public sealed class LariEventStreamingObserver : IDisposable
{
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IRunEventBus _eventBus;
    private readonly ILariEventRouter _router;
    private readonly ILogger<LariEventStreamingObserver>? _logger;
    private readonly IDistributedLockService? _locks;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lifecycleLock = new();
    private Task? _observerTask;
    private bool _disposed;

    /// <summary>Creates the observer. Nothing is read until <see cref="Start"/> is called.</summary>
    /// <param name="eventBus">The run-event bus to read; if it also implements <see cref="IRunEventFeed"/> and the observer watches all runs, the partitioned feed is used.</param>
    /// <param name="router">Receives every observed event.</param>
    /// <param name="logger">Logger for routing failures and reconnects; may be <see langword="null"/>.</param>
    /// <param name="locks">Distributed lock service for the partition leases of a shared feed; a process-local feed does not use it.</param>
    public LariEventStreamingObserver(
        IRunEventBus eventBus,
        ILariEventRouter router,
        ILogger<LariEventStreamingObserver>? logger = null,
        IDistributedLockService? locks = null)
    {
        _eventBus = eventBus;
        _router = router;
        _logger = logger;
        _locks = locks;
    }

    /// <summary>
    /// Starts observing in the background; calling it again while it runs does nothing. Without a run id every run is observed (through the partitioned feed when the bus has one,
    /// otherwise through a subscription that reconnects with a delay that doubles from 250 ms up to 30 s). A router failure is logged and the next event is still routed.
    /// </summary>
    /// <param name="runId">Run to observe, or <see langword="null"/> (or the empty id) for all runs.</param>
    /// <exception cref="ObjectDisposedException">The observer was disposed.</exception>
    public void Start(AgentRunId? runId = null)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_observerTask is not null)
            {
                return;
            }

            if ((runId is null || runId == AgentRunId.Empty) && _eventBus is IRunEventFeed { IsAvailable: false })
            {
                throw new InvalidOperationException(
                    "The run event feed is turned off on the event bus (FeedEnabled is false), so the event streaming observer cannot start.");
            }

            // Empty means all runs for the infrastructure event bus contract.
            _observerTask = Task.Run(() => ObserveAsync(runId ?? AgentRunId.Empty));
        }
    }

    /// <summary>Cancels the observation and waits until the background loop has ended; completes at once when it was never started.</summary>
    /// <param name="cancellationToken">Stops the wait (not the observation, which is already cancelled).</param>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? observerTask;
        lock (_lifecycleLock)
        {
            if (!_disposed)
            {
                _cts.Cancel();
            }

            observerTask = _observerTask;
        }

        if (observerTask is not null)
        {
            await observerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ObserveAsync(AgentRunId runId)
    {
        if (runId == AgentRunId.Empty && _eventBus is IRunEventFeed feed)
        {
            await ObserveFeedAsync(feed).ConfigureAwait(false);
            return;
        }

        var retryDelay = InitialRetryDelay;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await foreach (var @event in _eventBus.SubscribeAsync(runId, cancellationToken: _cts.Token)
                                   .ConfigureAwait(false))
                {
                    try
                    {
                        await _router.RouteEventAsync(@event, _cts.Token).ConfigureAwait(false);
                        retryDelay = InitialRetryDelay;
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        // One failing sink must not end routing for every later event.
                        _logger?.LogError(
                            exception,
                            "Routing event {EventId} of run {RunId} failed; later events are still routed.",
                            @event.EventId,
                            @event.RunId);
                    }
                }

                if (_cts.IsCancellationRequested)
                {
                    return;
                }

                _logger?.LogWarning(
                    "The run-event subscription completed unexpectedly; reconnecting in {RetryDelay}.",
                    retryDelay);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                // Normal host shutdown cancels the bus subscription.
                return;
            }
            catch (Exception exception)
            {
                _logger?.LogError(
                    exception,
                    "The run-event subscription stopped unexpectedly; reconnecting in {RetryDelay}.",
                    retryDelay);
            }

            try
            {
                await Task.Delay(retryDelay, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }

            retryDelay = TimeSpan.FromMilliseconds(
                Math.Min(retryDelay.TotalMilliseconds * 2, MaximumRetryDelay.TotalMilliseconds));
        }
    }

    private async Task ObserveFeedAsync(IRunEventFeed feed)
    {
        // One consumer name per observer, so two replicas (or two observers of one process) are two consumers of the group.
        var consumer = $"{Environment.MachineName}-{Guid.NewGuid():N}";
        var supervisors = Enumerable.Range(0, Math.Max(1, feed.PartitionCount))
            // A process-local feed has no other reader and needs no lease: it must keep working when Redis is down.
            .Select(partition => new FeedPartitionSupervisor(feed, _router, feed.IsShared ? _locks : null, partition, consumer, _logger)
                .RunAsync(_cts.Token));
        await Task.WhenAll(supervisors).ConfigureAwait(false);
    }

    /// <summary>Cancels the observation without waiting for it; the cancellation source is released once the background loop has ended. Calling it again does nothing.</summary>
    public void Dispose()
    {
        Task? observerTask;
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cts.Cancel();
            observerTask = _observerTask;
        }

        if (observerTask is null || observerTask.IsCompleted)
        {
            _cts.Dispose();
            return;
        }

        _ = DisposeCancellationSourceAfterAsync(observerTask, _cts);
    }

    private static async Task DisposeCancellationSourceAfterAsync(
        Task observerTask,
        CancellationTokenSource cancellationTokenSource)
    {
        try
        {
            await observerTask.ConfigureAwait(false);
        }
        catch
        {
            // Observe any unexpected failure before releasing the token source.
        }

        cancellationTokenSource.Dispose();
    }
}
