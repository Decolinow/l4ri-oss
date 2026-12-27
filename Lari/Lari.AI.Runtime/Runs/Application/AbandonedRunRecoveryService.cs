using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Implements the "first recovery milestone" of spec section 23.3: periodically scans
/// runs stuck in <see cref="AgentRunState.Running"/> and marks them failed once
/// their coordination lease is free, i.e. no
/// <see cref="Orchestration.DistributedAgentRunOrchestrator"/> instance is still
/// renewing it, so the worker that owned the run is gone (crashed, restarted,
/// or lost connectivity) rather than merely slow. Arbitrary-step resume is
/// intentionally out of scope here: the run is marked failed and a new user
/// request is required to retry it, per spec.
///
/// Only runs whose last heartbeat is older than <c>staleAfter</c> are candidates. A
/// healthy worker records a heartbeat each time it renews its lease, so a run that has
/// not been heartbeated for longer than the lease duration has an expired lease. The
/// lease itself is still the authority: a candidate is only recovered if its lock can
/// be acquired, so a slow but live worker is never interrupted.
///
/// Only meaningful when runs are actually processed under a lease (Redis-backed
/// distributed orchestration); the host only registers this service in that
/// configuration.
/// </summary>
public sealed class AbandonedRunRecoveryService : BackgroundService
{
    /// <summary>Default sweep interval.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Default heartbeat age after which a running run becomes a candidate. Equal to the
    /// lease duration used by <see cref="Orchestration.DistributedAgentRunOrchestrator"/>.
    /// </summary>
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>Default number of candidates fetched per page.</summary>
    public const int DefaultPageSize = 100;

    private static readonly TimeSpan ReclaimLeaseDuration = TimeSpan.FromSeconds(30);
    private const string AbandonedReason =
        "The run was interrupted: the server executing it stopped before it finished, for example in a restart. It does not resume on its own; run it again to retry.";

    private readonly IRunStore _runStore;
    private readonly IDistributedLockService _lockService;
    private readonly IRunEventBus _runEventBus;
    private readonly ILogger<AbandonedRunRecoveryService> _logger;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _staleAfter;
    private readonly int _pageSize;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Creates the service; it runs every <paramref name="pollInterval"/> (a default when <c>null</c>).
    /// </summary>
    public AbandonedRunRecoveryService(
        IRunStore runStore,
        IDistributedLockService lockService,
        IRunEventBus runEventBus,
        ILogger<AbandonedRunRecoveryService> logger,
        TimeSpan? pollInterval = null,
        TimeSpan? staleAfter = null,
        int? pageSize = null,
        TimeProvider? timeProvider = null)
    {
        _runStore = runStore;
        _lockService = lockService;
        _runEventBus = runEventBus;
        _logger = logger;
        _pollInterval = pollInterval ?? DefaultPollInterval;
        _staleAfter = staleAfter ?? DefaultStaleAfter;
        _pageSize = pageSize ?? DefaultPageSize;
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (_staleAfter <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(staleAfter), _staleAfter, "staleAfter must be positive.");
        }

        if (_pageSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), _pageSize, "pageSize must be greater than zero.");
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RecoverAbandonedRunsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Abandoned-run recovery sweep failed.");
            }

            try
            {
                await Task.Delay(_pollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Runs a single sweep. Exposed separately from <see cref="ExecuteAsync"/>
    /// so tests can invoke exactly one pass deterministically. Candidates are
    /// read in pages so a large backlog never becomes one unbounded query.
    /// </summary>
    public async Task RecoverAbandonedRunsAsync(CancellationToken cancellationToken = default)
    {
        var heartbeatBefore = _timeProvider.GetUtcNow() - _staleAfter;

        // A run whose worker died before it started never gets a heartbeat, and stays Queued or Created.
        await RecoverStateAsync(AgentRunState.Running, heartbeatBefore, cancellationToken);
        await RecoverStateAsync(AgentRunState.Queued, heartbeatBefore, cancellationToken);
        await RecoverStateAsync(AgentRunState.Created, heartbeatBefore, cancellationToken);
    }

    private async Task RecoverStateAsync(
        AgentRunState state,
        DateTimeOffset heartbeatBefore,
        CancellationToken cancellationToken)
    {
        AgentRunId? cursor = null;

        while (true)
        {
            var page = await _runStore.ListStaleByStateAsync(
                state,
                heartbeatBefore,
                cursor,
                _pageSize,
                cancellationToken);
            if (page.Count == 0)
            {
                return;
            }

            foreach (var run in page)
            {
                await TryRecoverAsync(run, heartbeatBefore, cancellationToken);
            }

            if (page.Count < _pageSize)
            {
                return;
            }

            cursor = page[^1].Id;
        }
    }

    private async Task TryRecoverAsync(
        AgentRun run,
        DateTimeOffset heartbeatBefore,
        CancellationToken cancellationToken)
    {
        if (await HasFreshRootWorkerAsync(run, heartbeatBefore, cancellationToken))
        {
            _logger.LogDebug(
                "Skipped delegated run {RunId}; its root run {RootRunId} still has an active worker heartbeat.",
                run.Id,
                run.RootRunId ?? run.ParentRunId);
            return;
        }

        var handle = await _lockService.AcquireLockAsync(
            $"run_lock:{run.Id.Value}",
            ReclaimLeaseDuration,
            cancellationToken);
        if (handle is null)
        {
            // A worker is still actively renewing the lease; nothing to do.
            return;
        }

        try
        {
            // The run may have completed between the store scan and acquiring
            // the lease; re-check before mutating it.
            var current = await _runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
            if (current is null || current.State != run.State)
            {
                return;
            }

            var recoveredAt = _timeProvider.GetUtcNow();

            // Taking the lease gave this sweep a new fencing token, higher than that of the worker that held it before.
            // Recording it with the terminal write shuts that worker out: if it comes back, its writes are refused.
            var fencingToken = handle.FencingToken;
            if (!await _runEventBus.FenceAsync(run.Id, fencingToken, cancellationToken))
            {
                _logger.LogWarning(
                    "Skipped abandoned-run recovery for {RunId}; the event bus holds a newer fencing token than {FencingToken}.",
                    run.Id,
                    fencingToken);
                return;
            }

            try
            {
                if (!await _runStore.CompleteAsync(
                        new RunCompletion(run.Id, AgentRunState.Failed, recoveredAt, AbandonedReason),
                        fencingToken,
                        cancellationToken))
                {
                    _logger.LogWarning(
                        "Skipped abandoned-run recovery for {RunId}; the run store holds a newer fencing token than {FencingToken}.",
                        run.Id,
                        fencingToken);
                    return;
                }
            }
            catch (InvalidOperationException)
            {
                // The lease serializes normal workers, but a state transition can still win
                // between the read above and this conditional store update. Treat that race as
                // a stale candidate rather than aborting the rest of the sweep.
                var latest = await _runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
                if (latest is null || latest.State != run.State)
                {
                    _logger.LogDebug(
                        "Skipped abandoned-run recovery for {RunId}; its state changed to {RunState}.",
                        run.Id,
                        latest?.State);
                    return;
                }

                throw;
            }

            _logger.LogWarning("Marked abandoned run {RunId} as failed.", run.Id);

            var lastSequence = await _runEventBus.GetLastSequenceAsync(run.Id, cancellationToken);
            if (!await _runEventBus.PublishAsync(
                    new AgentRunEvent(AgentRunEventType.RunFailed, AbandonedReason, recoveredAt)
                    {
                        RunId = run.Id,
                        TenantId = run.TenantId,
                        Sequence = lastSequence + 1,
                        Error = new AgentRunError("abandoned", Retryable: true)
                    },
                    fencingToken,
                    cancellationToken))
            {
                _logger.LogWarning("The event bus refused the RunFailed event of recovered run {RunId}.", run.Id);
            }
        }
        finally
        {
            await handle.DisposeAsync();
        }
    }

    /// <summary>
    /// Delegated child runs execute inline inside the root run's worker rather than acquiring their own lease.
    /// Their records therefore have no child heartbeat while the root worker renews its lease. Keep those records
    /// alive while that root heartbeat is fresh; if the root worker also becomes stale, normal recovery can reclaim
    /// both records on the next sweep.
    /// </summary>
    private async Task<bool> HasFreshRootWorkerAsync(
        AgentRun run,
        DateTimeOffset heartbeatBefore,
        CancellationToken cancellationToken)
    {
        if (run.ParentRunId is null)
        {
            return false;
        }

        var rootRunId = run.RootRunId ?? run.ParentRunId;
        if (rootRunId == run.Id)
        {
            return false;
        }

        var rootRun = await _runStore.GetAsync(rootRunId, run.TenantId, cancellationToken);
        return rootRun is { State: AgentRunState.Running }
            && (rootRun.LastHeartbeatAt ?? rootRun.CreatedAt) >= heartbeatBefore;
    }
}
