using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Removes finished runs, run events and idle conversations older than the retention of their tenant, in batches, on a schedule.
/// Finished work plans expire with the same retention. Active runs and pinned conversations are never removed. The step records, checkpoints and artifact records of a removed run go with it.
/// Nothing is removed while an override that keeps data longer than the default names a tenant the catalog does not have.
/// Registered unless <c>Runs:Retention:Enabled</c> is false.
/// </summary>
public sealed class RunHistoryRetentionService : BackgroundService
{
    private readonly IRunStore _runs;
    private readonly IAgentRunEventStore _events;
    private readonly RunHistoryRetentionOptions _options;
    private readonly ILogger<RunHistoryRetentionService>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ConversationRetention? _conversations;
    private readonly ITenantStore? _tenants;
    private readonly RunSessionCleanup? _records;
    private readonly IWorkPlanStore? _plans;

    /// <summary>Creates the service over the run store and the event store with the retention options.</summary>
    public RunHistoryRetentionService(
        IRunStore runs,
        IAgentRunEventStore events,
        RunHistoryRetentionOptions options,
        ILogger<RunHistoryRetentionService>? logger = null,
        TimeProvider? timeProvider = null,
        ConversationRetention? conversations = null,
        ITenantStore? tenants = null,
        RunSessionCleanup? records = null,
        IWorkPlanStore? plans = null)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Retention, "The retention must be positive.");
        }

        if (options.Interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.Interval, "The interval must be positive.");
        }

        if (options.BatchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.BatchSize, "The batch size must be positive.");
        }

        _runs = runs;
        _events = events;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _conversations = conversations;
        _tenants = tenants;
        _records = records;
        _plans = plans;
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
                _logger?.LogWarning(exception, "The run history retention sweep failed.");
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

    /// <summary>Runs one sweep, batch after batch until a batch comes back short, and returns the rows removed. Exposed so a test can run exactly one pass.</summary>
    public async Task<(int Runs, int Events)> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var batch = _options.BatchSize;
        var overrides = _options.Tenants;
        var runs = 0;
        var events = 0;

        // Listed before anything is removed: an override under a wrong id leaves the real tenant on the default.
        var catalog = _tenants is null
            ? []
            : (await _tenants.ListAsync(includeDeleted: true, cancellationToken).ConfigureAwait(false)).Select(tenant => tenant.Id).ToArray();
        if (!CheckOverrides(catalog))
        {
            return (0, 0);
        }

        // The sweep over all tenants uses the longest retention, so no tenant loses data early; a tenant that keeps forever turns it off.
        if (overrides.Values.All(value => value is not null))
        {
            var longest = overrides.Values.Select(value => value!.Value).Append(_options.Retention).Max();
            var cutoff = now - longest;
            runs += await DrainAsync(ct => DeleteRunsAsync(null, cutoff, ct), cancellationToken).ConfigureAwait(false);
            events += await DrainAsync(ct => _events.DeleteOlderThanAsync(cutoff, batch, ct), cancellationToken).ConfigureAwait(false);
        }

        var conversations = 0;
        var plans = 0;
        if (overrides.Count > 0 || _conversations is not null || _plans is not null)
        {
            // The catalog, deleted tenants included, plus the tenants the configuration names.
            foreach (var tenantId in catalog.Concat(overrides.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (_options.RetentionFor(tenantId) is not { } retention)
                {
                    continue;
                }

                var cutoff = now - retention;
                try
                {
                    if (overrides.Count > 0)
                    {
                        runs += await DrainAsync(ct => DeleteRunsAsync(tenantId, cutoff, ct), cancellationToken).ConfigureAwait(false);
                        events += await DrainAsync(ct => _events.DeleteOlderThanAsync(tenantId, cutoff, batch, ct), cancellationToken).ConfigureAwait(false);
                    }

                    if (_conversations is not null)
                    {
                        conversations += await _conversations.SweepTenantAsync(tenantId, cutoff, batch, cancellationToken).ConfigureAwait(false);
                    }

                    if (_plans is not null)
                    {
                        plans += await DrainAsync(ct => _plans.DeleteFinishedBeforeAsync(tenantId, cutoff, batch, ct), cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogWarning(exception, "The retention sweep of tenant {TenantId} failed.", tenantId);
                }
            }
        }

        if (plans > 0)
        {
            _logger?.LogInformation("Retention removed {Plans} finished work plans.", plans);
        }

        if (runs > 0 || events > 0 || conversations > 0)
        {
            _logger?.LogInformation(
                "Retention removed {Runs} finished runs, {Events} run events and {Conversations} conversations.", runs, events, conversations);
        }

        return (runs, events);
    }

    // False when nothing may be removed. A host without a catalog (or with an empty one) has nothing to check the ids against, and there
    // only the tenants the configuration names are swept apart from the pass at the longest retention.
    private bool CheckOverrides(IReadOnlyCollection<string> catalog)
    {
        if (catalog.Count == 0)
        {
            return true;
        }

        var known = catalog.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = _options.Tenants.Where(tenant => !known.Contains(tenant.Key)).ToArray();
        if (unknown.Length == 0)
        {
            return true;
        }

        var ids = string.Join(", ", unknown.Select(tenant => tenant.Key));
        if (unknown.Any(tenant => tenant.Value is not { } value || value > _options.Retention))
        {
            _logger?.LogError(
                "Retention removed nothing: Runs:Retention:Tenants keeps data longer than the default for {TenantIds}, which the tenant catalog does not have. "
                + "Correct the id, or remove the override.",
                ids);
            return false;
        }

        _logger?.LogWarning(
            "Runs:Retention:Tenants names {TenantIds}, which the tenant catalog does not have; the override applies to no known tenant.", ids);
        return true;
    }

    // One batch. The records of the runs go first: while a run exists, the next sweep finds it again and retries what failed.
    private async ValueTask<int> DeleteRunsAsync(string? tenantId, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var batch = _options.BatchSize;
        if (_records is not null
            && await _runs.ListTerminalOlderThanAsync(tenantId, cutoff, batch, cancellationToken).ConfigureAwait(false) is { } expired)
        {
            var removed = 0;
            foreach (var group in expired.GroupBy(run => run.TenantId, StringComparer.Ordinal))
            {
                var ids = group.Select(run => run.RunId).ToArray();
                await _records.DeleteRunRecordsAsync(group.Key, ids, cancellationToken).ConfigureAwait(false);
                removed += await _runs.DeleteTerminalByIdsAsync(group.Key, ids, cancellationToken).ConfigureAwait(false);
            }

            return removed;
        }

        return tenantId is null
            ? await _runs.DeleteTerminalOlderThanAsync(cutoff, batch, cancellationToken).ConfigureAwait(false)
            : await _runs.DeleteTerminalOlderThanAsync(tenantId, cutoff, batch, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> DrainAsync(Func<CancellationToken, ValueTask<int>> removeBatch, CancellationToken cancellationToken)
    {
        var total = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var removed = await removeBatch(cancellationToken).ConfigureAwait(false);
            total += removed;
            if (removed < _options.BatchSize)
            {
                return total;
            }
        }
    }
}
