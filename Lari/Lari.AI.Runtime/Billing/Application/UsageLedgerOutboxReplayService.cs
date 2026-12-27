using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Replays the rows parked in the <see cref="UsageLedgerOutbox"/> into the ledger store: once at startup, then every
/// <see cref="UsageLedgerOptions.OutboxReplayIntervalSeconds"/>. A pass writes the oldest file first, deletes it after the store
/// accepted the row (the insert is idempotent on the row id, so a replay of a row that was written after all is a no-op) and stops
/// at the first failure. Folders of other instances whose files are older than five minutes are replayed under the lease
/// <c>usage-ledger-outbox-replay</c>, so the rows of a replaced pod are not stranded.
/// </summary>
public sealed class UsageLedgerOutboxReplayService : BackgroundService
{
    /// <summary>Name of the distributed lease that lets one instance replay the files of other instances.</summary>
    public const string OrphanLeaseKey = "usage-ledger-outbox-replay";

    /// <summary>How old a file of another instance has to be before this instance replays it.</summary>
    public static readonly TimeSpan OrphanAge = TimeSpan.FromMinutes(5);

    private readonly UsageLedgerOutbox _outbox;
    private readonly IEmbeddingUsageStore? _store;
    private readonly UsageLedgerOptions _options;
    private readonly IDistributedLockService? _locks;
    private readonly ILogger<UsageLedgerOutboxReplayService>? _logger;
    private readonly TimeProvider _time;
    private readonly IUsageRollupStore? _rollups;

    /// <summary>Creates the service.</summary>
    public UsageLedgerOutboxReplayService(
        UsageLedgerOutbox outbox,
        UsageLedgerOptions options,
        IEmbeddingUsageStore? store = null,
        IDistributedLockService? locks = null,
        ILogger<UsageLedgerOutboxReplayService>? logger = null,
        TimeProvider? time = null,
        IUsageRollupStore? rollups = null)
    {
        _rollups = rollups;
        _outbox = outbox;
        _store = store;
        _options = options;
        _locks = locks;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_store is null)
        {
            return;
        }

        // Replay before the first interval, so a restart after an outage does not wait.
        await ReplayAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.OutboxReplayIntervalSeconds), _time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await ReplayAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass over this instance's files and, under the lease, the orphans. Returns how many rows were written to the store.</summary>
    public async Task<int> ReplayAsync(CancellationToken cancellationToken)
    {
        var written = 0;
        if (_store is null)
        {
            return written;
        }

        try
        {
            written += await ReplayFilesAsync(_outbox.ListOwn(), cancellationToken);
            var orphans = _outbox.ListOrphans(OrphanAge, _time.GetUtcNow());
            if (orphans.Count > 0)
            {
                IDistributedLockHandle? lease = null;
                try
                {
                    if (_locks is not null)
                    {
                        lease = await _locks.AcquireLockAsync(OrphanLeaseKey, TimeSpan.FromMinutes(5), cancellationToken);
                        if (lease is null)
                        {
                            // Another instance holds the lease and replays them.
                            return written;
                        }
                    }

                    if (lease is null)
                    {
                        written += await ReplayFilesAsync(orphans, cancellationToken);
                    }
                    else
                    {
                        // The lease is renewed while the orphans are replayed, and the replay stops when it is lost.
                        var replayed = 0;
                        var held = await DistributedLockRenewal.RunWithRenewalAsync(
                            lease,
                            _time,
                            async token => replayed = await ReplayFilesAsync(orphans, token),
                            cancellationToken);
                        written += replayed;
                        if (!held)
                        {
                            _logger?.LogWarning("The lease of the ledger outbox orphans was lost during the replay; another instance may replay them, and this one stopped.");
                        }
                    }
                }
                finally
                {
                    if (lease is not null)
                    {
                        await lease.DisposeAsync();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "The ledger outbox replay failed; it is tried again at the next interval.");
        }

        return written;
    }

    private async Task<int> ReplayFilesAsync(IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        var written = 0;
        foreach (var file in files)
        {
            var record = UsageLedgerOutbox.TryRead(file);
            if (record is null)
            {
                _logger?.LogError("The parked ledger row {File} is not readable and is set aside.", file);
                _outbox.Quarantine(file);
                LariDiagnostics.RecordLedgerWriteFailure("lost", null);
                continue;
            }

            try
            {
                await _store!.RecordAsync(record, cancellationToken);
                await LateUsageRows.MarkDayDirtyAsync(_rollups, record.TenantId, record.Timestamp, _time.GetUtcNow(), _logger, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The store is still down: stop here, the order stays and the next pass starts with the same file.
                _logger?.LogWarning(exception, "Replaying the parked ledger row {RowId} failed; the outbox keeps it.", record.Id);
                break;
            }

            _outbox.Remove(file);
            written++;
        }

        if (written > 0)
        {
            _logger?.LogInformation("Replayed {Count} parked ledger rows into the store.", written);
        }

        return written;
    }
}
