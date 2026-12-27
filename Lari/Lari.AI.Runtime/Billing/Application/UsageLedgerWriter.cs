using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Default <see cref="IUsageLedgerWriter"/>: writes the row to the ledger store, retries a failed write
/// (<see cref="UsageLedgerOptions.WriteRetries"/> times, with growing delays), then parks the row in the durable
/// <see cref="UsageLedgerOutbox"/> that <see cref="UsageLedgerOutboxReplayService"/> replays. Every outcome that is not a plain
/// write is counted (<c>lari.ledger.write_failures</c>) and logged, and the caller carries on: a failing ledger never fails a run.
/// Without a store there is no ledger and the call does nothing.
/// </summary>
public sealed class UsageLedgerWriter : IUsageLedgerWriter
{
    private readonly IEmbeddingUsageStore? _store;
    private readonly UsageLedgerOptions _options;
    private readonly UsageLedgerOutbox? _outbox;
    private readonly ILogger? _logger;
    private readonly IAgentRegistry? _agents;
    private readonly IUsageRollupStore? _rollups;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(string TenantId, string AgentId), (string? Name, DateTimeOffset At)> _names = new();

    /// <summary>How long a resolved agent name is reused before the registry is asked again (a rename shows on rows written after this).</summary>
    private static readonly TimeSpan NameTtl = TimeSpan.FromMinutes(5);

    /// <summary>Creates the writer; <paramref name="store"/> may be <c>null</c>.</summary>
    public UsageLedgerWriter(
        IEmbeddingUsageStore? store,
        UsageLedgerOptions? options = null,
        UsageLedgerOutbox? outbox = null,
        ILogger<UsageLedgerWriter>? logger = null,
        IAgentRegistry? agents = null,
        IUsageRollupStore? rollups = null,
        TimeProvider? clock = null)
    {
        _agents = agents;
        _rollups = rollups;
        _clock = clock ?? TimeProvider.System;
        _store = store;
        _options = options ?? new UsageLedgerOptions();
        _outbox = outbox;
        _logger = logger;
        if (outbox is not null)
        {
            LariDiagnostics.OutboxPending = outbox.PendingCount;
        }
    }

    /// <summary>A writer over <paramref name="store"/> with the default retries and no outbox, or <c>null</c> when there is no store.</summary>
    public static UsageLedgerWriter? Over(
        IEmbeddingUsageStore? store,
        UsageLedgerOptions? options = null,
        UsageLedgerOutbox? outbox = null,
        IUsageRollupStore? rollups = null,
        TimeProvider? clock = null)
        => store is null ? null : new UsageLedgerWriter(store, options, outbox, rollups: rollups, clock: clock);

    /// <inheritdoc />
    public async ValueTask WriteAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
        => await WriteWithOutcomeAsync(record, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<UsageLedgerWriteOutcome> WriteWithOutcomeAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_store is null)
        {
            return UsageLedgerWriteOutcome.Stored;
        }

        if (record.Timestamp == default)
        {
            record = record with { Timestamp = DateTimeOffset.UtcNow };
        }

        record = await WithAgentNameAsync(record, cancellationToken);

        Exception? last = null;
        var attempts = _options.WriteRetries + 1;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                await _store.RecordAsync(record, cancellationToken);
                await LateUsageRows.MarkDayDirtyAsync(_rollups, record.TenantId, record.Timestamp, _clock.GetUtcNow(), _logger, cancellationToken).ConfigureAwait(false);
                return UsageLedgerWriteOutcome.Stored;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller gave up: the row is still owed, so it is parked before the cancellation is passed on.
                Park(record, new OperationCanceledException(cancellationToken));
                throw;
            }
            catch (Exception exception)
            {
                last = exception;
                _logger?.LogWarning(
                    exception,
                    "Ledger write {Attempt} of {Attempts} failed for tenant {TenantId} ({Purpose}).",
                    attempt + 1, attempts, record.TenantId, record.Purpose);
            }

            if (attempt + 1 < attempts)
            {
                try
                {
                    await Task.Delay(Delay(attempt), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Park(record, last);
                    throw;
                }
            }
        }

        return Park(record, last);
    }

    /// <summary>
    /// Stamps the agent name on the row: the name the call site gave (trimmed and clipped), else the name of the agent in the registry
    /// when the row names an agent (the memory, retrieval and embedding paths only know the id). A registry that fails or does not know the
    /// agent leaves the name empty; it never stops the write.
    /// </summary>
    private async ValueTask<EmbeddingUsageRecord> WithAgentNameAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken)
    {
        var name = Clip(record.AgentName);
        if (name is null && _agents is not null && !string.IsNullOrWhiteSpace(record.AgentId) && Guid.TryParse(record.AgentId, out var id))
        {
            var key = (record.TenantId, record.AgentId);
            if (_names.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < NameTtl)
            {
                name = cached.Name;
            }
            else
            {
                try
                {
                    name = Clip((await _agents.GetAsync(new AgentId(id), record.TenantId, null, cancellationToken))?.Name);
                    if (_names.Count > 2048) _names.Clear();
                    _names[key] = (name, DateTimeOffset.UtcNow);
                }
                catch (Exception exception)
                {
                    _logger?.LogDebug(exception, "Could not read the name of agent {AgentId} for a ledger row.", record.AgentId);
                }
            }
        }

        return string.Equals(name, record.AgentName, StringComparison.Ordinal) ? record : record with { AgentName = name };
    }

    private static string? Clip(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length > EmbeddingUsageRecord.AgentNameMaxLength ? trimmed[..EmbeddingUsageRecord.AgentNameMaxLength] : trimmed;
    }

    private TimeSpan Delay(int attempt)
        => TimeSpan.FromMilliseconds(_options.RetryBaseDelayMs * Math.Pow(5, attempt));

    private UsageLedgerWriteOutcome Park(EmbeddingUsageRecord record, Exception? cause)
    {
        if (_outbox is not null && _outbox.TryPark(record))
        {
            LariDiagnostics.RecordLedgerWriteFailure("parked", record.Purpose);
            _logger?.LogWarning(
                cause,
                "The ledger store is not accepting writes; the row {RowId} of tenant {TenantId} ({Purpose}) is parked in the outbox and will be replayed.",
                record.Id, record.TenantId, record.Purpose);
            return UsageLedgerWriteOutcome.Parked;
        }

        LariDiagnostics.RecordLedgerWriteFailure("lost", record.Purpose);
        _logger?.LogError(
            cause,
            "A usage ledger row is lost: the store is down and {Reason}. RowId={RowId} Tenant={TenantId} Purpose={Purpose} Tokens={Tokens} Cost={Cost}.",
            _outbox is null ? "no outbox is configured" : "the outbox is full or not writable",
            record.Id, record.TenantId, record.Purpose, record.Tokens, record.Cost);
        return UsageLedgerWriteOutcome.Lost;
    }
}
