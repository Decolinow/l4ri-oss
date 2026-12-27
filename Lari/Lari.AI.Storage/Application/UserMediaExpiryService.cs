using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Storage.Application;

/// <summary>
/// The hourly sweeper of the user media store (<c>Lari:UserMedia:ExpiryIntervalMinutes</c>). Each pass takes the lease
/// <see cref="LeaseName"/> from the index store, so with several replicas only one sweeps at a time, then calls
/// <see cref="IUserMediaStore.ExpireDueAsync"/>. A pass that throws is logged and tried again at the next interval.
/// </summary>
public sealed class UserMediaExpiryService : BackgroundService
{
    /// <summary>The name of the lease replicas compete for.</summary>
    public const string LeaseName = "user-media-expiry";

    /// <summary>How long a lease lasts; a sweeper that dies frees it after this time.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(15);

    private readonly IUserMediaStore _store;
    private readonly IUserMediaRecordStore _records;
    private readonly UserMediaOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<UserMediaExpiryService>? _logger;
    private readonly string _holder = Guid.NewGuid().ToString("N");

    /// <summary>Creates the sweeper.</summary>
    public UserMediaExpiryService(
        IUserMediaStore store,
        IUserMediaRecordStore records,
        UserMediaOptions options,
        TimeProvider? time = null,
        ILogger<UserMediaExpiryService>? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_options.ExpiryIntervalMinutes), _time);
            do
            {
                try
                {
                    await RunPassAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogError(exception, "The user media expiry pass failed; it is tried again at the next interval.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass. Returns <c>null</c> when another replica holds the lease, otherwise what the sweep did.</summary>
    public async Task<UserMediaExpiryResult?> RunPassAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!await _records.TryAcquireLeaseAsync(LeaseName, _holder, now, LeaseDuration, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var result = await _store.ExpireDueAsync(now, _options.ExpiryBatchSize, cancellationToken).ConfigureAwait(false);
            if (result.Expired > 0 || result.Failed > 0 || result.Purged > 0)
            {
                _logger?.LogInformation(
                    "User media expiry: {Expired} expired, {Failed} failed, {Purged} tombstones removed.",
                    result.Expired, result.Failed, result.Purged);
            }

            return result;
        }
        finally
        {
            await _records.ReleaseLeaseAsync(LeaseName, _holder, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
