using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Analytics.Parquet.Application;

/// <summary>
/// The scheduled trigger of the export. Every <see cref="WakeInterval"/> it looks at each active tenant and runs the export of the
/// tenants whose last success is before today's <c>Billing:Export:Schedule</c> (UTC), once that time has passed. A tenant whose last
/// run failed is tried again after <see cref="RetryAfterFailure"/>, not on every wake-up. A tenant whose lease another replica holds
/// is skipped. The service itself checks the host switch and the tenant's module enablement.
/// </summary>
public sealed class UsageExportHostedService : BackgroundService
{
    /// <summary>How often the service looks at the tenants.</summary>
    public static readonly TimeSpan WakeInterval = TimeSpan.FromMinutes(5);

    /// <summary>The wait before a tenant whose last run failed is tried again.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(30);

    private readonly ITenantStore? _tenants;
    private readonly IUsageExportService _export;
    private readonly IUsageExportStateStore _state;
    private readonly UsageExportOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<UsageExportHostedService>? _logger;

    /// <summary>Creates the trigger. It does nothing when the export is disabled or no tenant store is available.</summary>
    /// <param name="tenants">Source of the tenants to export; when <see langword="null"/> the service never runs a pass.</param>
    /// <param name="export">The export service that runs a tenant.</param>
    /// <param name="state">Store of the export status, used to decide whether a tenant is due or waiting after a failure.</param>
    /// <param name="options">The export settings; <see cref="UsageExportOptions.Enabled"/> and <see cref="UsageExportOptions.Schedule"/> decide whether and when it runs.</param>
    /// <param name="time">Clock and timer source; <see langword="null"/> uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">Logger for failed passes and tenants; may be <see langword="null"/>.</param>
    public UsageExportHostedService(
        ITenantStore? tenants,
        IUsageExportService export,
        IUsageExportStateStore state,
        UsageExportOptions options,
        TimeProvider? time = null,
        ILogger<UsageExportHostedService>? logger = null)
    {
        _tenants = tenants;
        _export = export;
        _state = state;
        _options = options;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns at once when the export is disabled or there is no tenant store. Otherwise it runs a pass at start and then one every <see cref="WakeInterval"/>
    /// until the host stops. A pass that throws is logged and retried at the next wake-up; cancellation ends the loop quietly.
    /// </remarks>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled || _tenants is null)
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(WakeInterval, _time);
            do
            {
                try
                {
                    await RunPassAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogError(exception, "The usage export pass failed; it is tried again at the next wake-up.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass over the tenants; returns how many tenants were exported (a tenant that is not due or is busy is not counted).</summary>
    public async Task<int> RunPassAsync(CancellationToken cancellationToken)
    {
        if (_tenants is null || !_options.Enabled)
        {
            return 0;
        }

        var now = _time.GetUtcNow();
        var scheduled = new DateTimeOffset(DateOnly.FromDateTime(now.UtcDateTime).ToDateTime(_options.Schedule), TimeSpan.Zero);
        if (now < scheduled)
        {
            return 0;
        }

        var exported = 0;
        foreach (var tenant in await _tenants.ListAsync(includeDeleted: false, cancellationToken))
        {
            if (tenant.Status == TenantStatus.Deleted)
            {
                continue;
            }

            try
            {
                var status = await _state.GetStatusAsync(tenant.Id, cancellationToken);
                if (status.LastSuccessAt is { } success && success >= scheduled)
                {
                    continue;
                }

                if (status.LastError is not null && status.LastRunAt is { } lastRun && now - lastRun < RetryAfterFailure)
                {
                    continue;
                }

                var result = await _export.RunAsync(tenant.Id, new UsageExportRequest(), cancellationToken);
                if (result.DaysExported > 0) exported++;
                if (result.Errors.Count > 0)
                {
                    _logger?.LogWarning("The usage export of a tenant ended with {Errors} error(s); it resumes on the next try.", result.Errors.Count);
                }
            }
            catch (UsageExportInProgressException)
            {
                // Another replica (or a manual run) holds the tenant: nothing to do.
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger?.LogError(exception, "The usage export of a tenant failed; it is tried again later.");
            }
        }

        return exported;
    }
}
