using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Shared;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Ends the runs that wait for the approval of a tool call longer than <see cref="ToolApprovalOptions.Timeout"/>, so a forgotten
/// approval does not stay in the queue and cannot be approved weeks later in a context that has changed. Runs that wait for a
/// command-line agent approval are left to that approval's own expiry. Several replicas may run it: ending a run is a compare-and-set.
/// </summary>
public sealed class ToolApprovalExpiryService : BackgroundService
{
    /// <summary>Default sweep interval.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(5);

    private const int PageSize = 100;

    private readonly IRunStore _runStore;
    private readonly IServiceProvider _services;
    private readonly ToolApprovalOptions _options;
    private readonly ILogger<ToolApprovalExpiryService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;

    /// <summary>Creates the service. The runtime is taken from <paramref name="services"/> when first needed.</summary>
    public ToolApprovalExpiryService(
        IRunStore runStore,
        IServiceProvider services,
        ToolApprovalOptions options,
        ILogger<ToolApprovalExpiryService> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        _runStore = runStore;
        _services = services;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.Timeout <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(_pollInterval, _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Expiring pending tool approvals failed.");
            }
        }
    }

    /// <summary>Makes one pass over the runs that wait for an approval.</summary>
    /// <returns>How many runs were ended.</returns>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        if (_options.Timeout <= TimeSpan.Zero)
        {
            return 0;
        }

        var now = _timeProvider.GetUtcNow();
        var ended = 0;
        AgentRunId? cursor = null;
        while (true)
        {
            var runs = await _runStore.ListStaleByStateAsync(AgentRunState.WaitingForApproval, now, cursor, PageSize, cancellationToken);
            foreach (var run in runs)
            {
                if (run.ToolCallCheckpoint is not { WaitingForApprovalCallId: not null, ApprovalGranted: null, CliPauseCount: null, CreatedAt: { } pausedAt }
                    || pausedAt + _options.Timeout > now)
                {
                    continue;
                }

                // Ending a delegated run continues its parent, which calls a model: an inactive tenant's runs keep waiting.
                if (await TenantActivity.IsInactiveAsync(
                        (ITenantStore?)_services.GetService(typeof(ITenantStore)), run.TenantId, cancellationToken))
                {
                    continue;
                }

                try
                {
                    var runtime = (IAgentRuntime)_services.GetService(typeof(IAgentRuntime))!;
                    await runtime.CancelWaitingRunAsync(run.Id, run.TenantId, cancellationToken);
                    ended++;
                }
                catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
                {
                    // Decided, resumed or ended meanwhile, or a runtime that cannot end waiting runs.
                    _logger.LogDebug("The pending approval of run {RunId} was not expired ({ExceptionType}).", run.Id.Value, exception.GetType().Name);
                }
            }

            if (runs.Count < PageSize)
            {
                break;
            }

            cursor = runs[^1].Id;
        }

        return ended;
    }
}
