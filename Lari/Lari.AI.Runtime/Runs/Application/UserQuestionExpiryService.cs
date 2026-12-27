using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Shared;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Expires the user questions that nobody answered in time and lets their runs go on. It also restarts a run whose response was
/// recorded but that is still waiting, which happens when the process stopped between recording the response and resuming. Several
/// replicas may run it: recording a response is a compare-and-set, and claiming the run to resume it is another.
/// </summary>
public sealed class UserQuestionExpiryService : BackgroundService
{
    /// <summary>Default sweep interval.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMinutes(1);

    private const int PageSize = 100;

    private readonly IRunStore _runStore;
    private readonly IServiceProvider _services;
    private readonly ILogger<UserQuestionExpiryService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;

    // Runs with a recorded response seen still waiting on the previous sweep: only then are they restarted, so a response that is
    // being resumed right now is left alone.
    private HashSet<Guid> _answeredAndWaiting = [];

    /// <summary>Creates the service. The runtime and the continuation dispatcher are taken from <paramref name="services"/> when first needed.</summary>
    public UserQuestionExpiryService(
        IRunStore runStore,
        IServiceProvider services,
        ILogger<UserQuestionExpiryService> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        _runStore = runStore;
        _services = services;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_runStore.SupportsUserQuestions)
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
                _logger.LogError(exception, "Expiring unanswered user questions failed.");
            }
        }
    }

    /// <summary>Makes one pass over the runs that wait for an answer.</summary>
    /// <returns>How many runs were handed over to continue.</returns>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var answered = new HashSet<Guid>();
        var resumed = 0;
        AgentRunId? cursor = null;
        while (true)
        {
            var runs = await _runStore.ListStaleByStateAsync(AgentRunState.WaitingForInput, now, cursor, PageSize, cancellationToken);
            foreach (var run in runs)
            {
                // A run that only waits on a delegated child has no question of its own.
                if (run.ToolCallCheckpoint?.UserQuestion is not { } pending)
                {
                    continue;
                }

                // Continuing a run calls a model: the runs of an inactive tenant keep waiting.
                if (await TenantActivity.IsInactiveAsync(
                        (ITenantStore?)_services.GetService(typeof(ITenantStore)), run.TenantId, cancellationToken))
                {
                    continue;
                }

                if (pending.Response is not null)
                {
                    if (_answeredAndWaiting.Contains(run.Id.Value))
                    {
                        await DispatchAsync(run, cancellationToken);
                        resumed++;
                    }
                    else
                    {
                        answered.Add(run.Id.Value);
                    }

                    continue;
                }

                if (pending.ExpiresAt > now)
                {
                    continue;
                }

                try
                {
                    var runtime = (IAgentRuntime)_services.GetService(typeof(IAgentRuntime))!;
                    await runtime.ExpireUserQuestionAsync(run.Id, run.TenantId, pending.CallId, cancellationToken);
                }
                catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
                {
                    // Answered, dismissed or cancelled meanwhile, or a runtime that cannot expire questions.
                    _logger.LogDebug("The question of run {RunId} was not expired ({ExceptionType}).", run.Id.Value, exception.GetType().Name);
                    continue;
                }

                await DispatchAsync(run, cancellationToken);
                resumed++;
            }

            if (runs.Count < PageSize)
            {
                break;
            }

            cursor = runs[^1].Id;
        }

        _answeredAndWaiting = answered;
        return resumed;
    }

    private ValueTask DispatchAsync(AgentRun run, CancellationToken cancellationToken)
    {
        var dispatcher = (IRunContinuationDispatcher?)_services.GetService(typeof(IRunContinuationDispatcher))
            ?? new OrchestratorRunContinuationDispatcher(_services);
        return dispatcher.DispatchAsync(run.Id, run.TenantId, cancellationToken);
    }
}
