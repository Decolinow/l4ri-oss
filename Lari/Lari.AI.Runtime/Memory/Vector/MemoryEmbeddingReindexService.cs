using System.Globalization;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// Runs the re-embedding and backfill runs of the tenants. A run is claimed with a lease on the durable embedding state (so several
/// instances cooperate and a crashed one never blocks a run), and goes through these steps:
/// <list type="number">
/// <item>Cancel: when the administrator asked for it, the jobs and the collections of the target generation are dropped and the run ends
/// as Cancelled. The active profile is untouched.</item>
/// <item>Enumeration: the live memories of the tenant are read through the keyset query of the audit store, newest first, page by page.
/// One idempotent vector job per memory is queued (kind Reindex into the target generation, or kind Backfill into the active generation
/// for the memories whose audit entry does not list the vector tier). The cursor and the count are saved after every page, so a restart
/// resumes where it stopped, and the cancel flag is read before every page.</item>
/// <item>Completion: when the enumeration is done and no job of the target generation is pending, running or failed (the vector job worker
/// retries failed jobs until they succeed or are dead), the run ends. A dead job makes the run Failed with <c>jobs_dead</c>, but only when
/// nothing else is still open, so no job is skipped by a run that is no longer Running; the administrator requeues the dead jobs and the
/// run continues. A backfill then completes. A re-embedding first makes a catch-up pass and then switches.</item>
/// <item>Catch-up (re-embedding only): saves made while the run was Running queue their own job for the target generation, but an instance
/// whose profile cache is older than the start of the run does not know it. After <see cref="MemoryEmbeddingReindexOptions.CatchUpDelay"/>
/// (longer than the cache lifetime) the enumeration is repeated once for the memories newer than its start (a few, bounded by the time the
/// run took); the idempotent enqueue ignores what has a job already. The switch waits for the jobs of that pass too.</item>
/// <item>Switch: one conditional write of the state makes the target profile (with its new generation) the active one and the run
/// Completed, and the profile cache is invalidated. After <see cref="MemoryEmbeddingReindexOptions.OldGenerationGrace"/> the collections of
/// the old generation are dropped, one per user found with a live memory (a grouped count of the audit store; the vector store port cannot
/// list collections). The generation is written into <see cref="MemoryEmbeddingState.PendingPurges"/> by the same write as the switch, so
/// a restart or a failed drop is retried by every pass of this service until it succeeds; the erasure of a memory removes its point from
/// such a generation meanwhile (also for a user who has no live memory left).</item>
/// </list>
/// </summary>
public sealed class MemoryEmbeddingReindexService(
    IMemoryEmbeddingStateStore states,
    IMemoryVectorJobStore jobs,
    IMemoryAuditStore audit,
    IMemoryEmbeddingProfileResolver resolver,
    IMemoryVectorWriter? writer,
    MemoryEmbeddingReindexOptions options,
    ILogger<MemoryEmbeddingReindexService>? logger = null,
    TimeProvider? clock = null) : BackgroundService
{
    /// <summary>The error code of a run that stopped because jobs of its generation are dead.</summary>
    public const string JobsDeadCode = "jobs_dead";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>A claimed run: the state as last written by this instance and the lease it holds.</summary>
    private sealed class Held(MemoryEmbeddingState state, DateTimeOffset lease)
    {
        public MemoryEmbeddingState State { get; set; } = state;

        public DateTimeOffset Lease { get; set; } = lease;

        public string TenantId => State.TenantId;

        public MemoryReindexRun Run => State.Run!;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = 0;
            try
            {
                worked = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "The memory embedding reindex pass failed.");
            }

            if (worked == 0)
            {
                try
                {
                    await Task.Delay(options.PollInterval, _clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>One pass: claims a due run (if any) and takes it as far as it can go. Returns 1 when a run was processed, else 0.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = Now();
        var claimed = await states.ClaimRunAsync(now, now + options.LeaseDuration, cancellationToken);
        await PublishActiveAsync(cancellationToken);
        if (claimed?.Run is null)
        {
            await ProcessDuePurgesAsync(cancellationToken);
            return 0;
        }

        var held = new Held(claimed, claimed.Run.LeaseUntil ?? now + options.LeaseDuration);
        try
        {
            await ProcessAsync(held, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The lease runs out and the run is claimed again: every step is safe to repeat.
            logger?.LogError(exception, "The memory embedding run {RunId} of tenant {TenantId} failed and is retried.", claimed.Run.Id, claimed.TenantId);
        }

        await ProcessDuePurgesAsync(cancellationToken);
        return 1;
    }

    private async Task ProcessAsync(Held held, CancellationToken cancellationToken)
    {
        if (held.Run.CancelRequested)
        {
            await CancelAsync(held, cancellationToken);
            return;
        }

        if (!held.Run.EnumerationDone && !await EnumerateAsync(held, cancellationToken))
        {
            return;
        }

        await CompleteAsync(held, cancellationToken);
    }

    // ---- enumeration -----------------------------------------------------------------------------------------------------

    /// <summary>Queues the jobs of every live memory. Returns true when the enumeration reached its end, false when the run was cancelled or lost.</summary>
    private async Task<bool> EnumerateAsync(Held held, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (!await RefreshAsync(held, cancellationToken))
            {
                return false;
            }

            if (held.Run.CancelRequested)
            {
                await CancelAsync(held, cancellationToken);
                return false;
            }

            var run = held.Run;
            var startedAt = run.EnumerationStartedAt ?? Now();
            var page = await audit.QueryLiveWritesAsync(
                held.TenantId, new MemoryMapQuery(null, Limit: options.PageSize, After: ParseCursor(run.Cursor)), cancellationToken);
            var queued = await EnqueueAsync(held, page.Items, cancellationToken);
            await ThrottleAsync(queued, cancellationToken);

            var done = page.Next is null;
            var next = EncodeCursor(page.Next);
            var saved = await SaveAsync(
                held,
                state => state with
                {
                    Run = state.Run! with
                    {
                        Enqueued = state.Run.Enqueued + queued,
                        Cursor = next ?? state.Run.Cursor,
                        EnumerationDone = done,
                        EnumerationStartedAt = state.Run.EnumerationStartedAt ?? startedAt
                    }
                },
                lease: null,
                cancellationToken);
            if (!saved)
            {
                return false;
            }

            if (done)
            {
                return true;
            }
        }
    }

    /// <summary>One idempotent job per live memory of the page that the mode asks for. Returns how many were queued.</summary>
    private async Task<int> EnqueueAsync(Held held, IReadOnlyList<MemoryAuditEntry> entries, CancellationToken cancellationToken)
    {
        var run = held.Run;
        var kind = run.Mode == MemoryReindexMode.Backfill ? MemoryVectorJobKind.Backfill : MemoryVectorJobKind.Reindex;
        var reason = run.Mode == MemoryReindexMode.Backfill ? "backfill" : "reindex";
        var now = Now();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queued = 0;
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.MemoryId) || !seen.Add(entry.MemoryId))
            {
                continue;
            }

            // A backfill queues the memories whose write did not reach the vector tier. An entry without the list of tiers (written before
            // the field existed) cannot tell, so it is queued as well: the upsert of a memory that is there already changes nothing.
            if (run.Mode == MemoryReindexMode.Backfill && entry.Tiers is { } tiers && tiers.Contains(MemoryTierKind.Vector))
            {
                continue;
            }

            await jobs.EnqueueAsync(
                new MemoryVectorJob(
                    MemoryVectorJob.BuildId(held.TenantId, entry.MemoryId, run.Target.Generation),
                    held.TenantId,
                    entry.UserId,
                    entry.MemoryId,
                    run.Target.Generation,
                    kind,
                    MemoryVectorJobState.Pending,
                    0,
                    now,
                    now,
                    now)
                {
                    Reason = reason,
                    AgentId = entry.AgentId?.Value.ToString(),
                    AgentName = entry.AgentName,
                    SessionId = entry.SessionId,
                    RunId = entry.RunId
                },
                cancellationToken);
            queued++;
        }

        return queued;
    }

    private async Task ThrottleAsync(int queued, CancellationToken cancellationToken)
    {
        if (options.MaxEnqueuePerSecond > 0 && queued > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(queued / (double)options.MaxEnqueuePerSecond), _clock, cancellationToken);
        }
    }

    // ---- completion --------------------------------------------------------------------------------------------------------

    private async Task CompleteAsync(Held held, CancellationToken cancellationToken)
    {
        var run = held.Run;
        var counts = await jobs.CountAsync(held.TenantId, null, run.Target.Generation, cancellationToken);
        var open = counts.Get(MemoryVectorJobState.Pending) + counts.Get(MemoryVectorJobState.Running) + counts.Get(MemoryVectorJobState.Failed);
        if (open > 0)
        {
            await SaveAsync(held, state => state, options.DrainCheckInterval, cancellationToken);
            return;
        }

        if (counts.Get(MemoryVectorJobState.Dead) > 0)
        {
            var failed = await SaveAsync(
                held,
                state => state.Run!.CancelRequested
                    ? null
                    : state with { Run = state.Run with { State = MemoryReindexState.Failed, ErrorCode = JobsDeadCode } },
                lease: null,
                cancellationToken);
            if (failed)
            {
                resolver.Invalidate(held.TenantId);
                RecordEnded("failed", run.Mode);
                logger?.LogWarning(
                    "The memory embedding run {RunId} of tenant {TenantId} stopped: {Dead} vector job(s) are dead. Requeue them to continue.",
                    run.Id, held.TenantId, counts.Get(MemoryVectorJobState.Dead));
            }

            return;
        }

        if (run.Mode == MemoryReindexMode.Backfill)
        {
            await FinishAsync(held, activate: false, cancellationToken);
            return;
        }

        if (!run.CatchUpDone)
        {
            await CatchUpAsync(held, cancellationToken);
            return;
        }

        await FinishAsync(held, activate: true, cancellationToken);
    }

    /// <summary>Waits until the profile caches of the other instances cannot be older than the run, then queues the jobs of the memories saved since the enumeration started.</summary>
    private async Task CatchUpAsync(Held held, CancellationToken cancellationToken)
    {
        var run = held.Run;
        var started = run.EnumerationStartedAt ?? run.CreatedAt;
        var wait = started + options.CatchUpDelay - Now();
        if (wait > TimeSpan.Zero)
        {
            await SaveAsync(held, state => state, wait < options.DrainCheckInterval ? wait : options.DrainCheckInterval, cancellationToken);
            return;
        }

        var from = started - options.CatchUpMargin;
        MemoryMapCursor? after = null;
        var queued = 0;
        while (true)
        {
            if (!await RefreshAsync(held, cancellationToken))
            {
                return;
            }

            if (held.Run.CancelRequested)
            {
                await CancelAsync(held, cancellationToken);
                return;
            }

            var page = await audit.QueryLiveWritesAsync(
                held.TenantId, new MemoryMapQuery(null, From: from, Limit: options.PageSize, After: after), cancellationToken);
            queued += await EnqueueAsync(held, page.Items, cancellationToken);
            await ThrottleAsync(page.Items.Count, cancellationToken);
            if (page.Next is null)
            {
                break;
            }

            after = page.Next;
        }

        await SaveAsync(
            held,
            state => state with { Run = state.Run! with { CatchUpDone = true, Enqueued = state.Run.Enqueued + queued } },
            options.DrainCheckInterval,
            cancellationToken);
    }

    /// <summary>Ends the run as Completed; a re-embedding also makes its target profile the active one in the same write.</summary>
    private async Task FinishAsync(Held held, bool activate, CancellationToken cancellationToken)
    {
        var run = held.Run;
        var previous = held.State.Active;
        var dropOld = activate && previous is not null && previous.Generation != run.Target.Generation;
        var saved = await SaveAsync(
            held,
            state => state.Run!.CancelRequested
                ? null
                : WithOptionalPurge(
                    state with
                    {
                        Active = activate ? run.Target : state.Active,
                        Run = state.Run with { State = MemoryReindexState.Completed, CompletedAt = Now(), ErrorCode = null }
                    },
                    dropOld ? previous!.Generation : null),
            lease: null,
            cancellationToken);
        if (!saved)
        {
            return;
        }

        resolver.Invalidate(held.TenantId);
        RecordEnded("completed", run.Mode);
        logger?.LogInformation(
            "The memory embedding run {RunId} of tenant {TenantId} completed ({Mode}, {Count} memories queued).",
            run.Id, held.TenantId, run.Mode, run.Enqueued);
    }

    /// <summary>
    /// The state with <paramref name="generation"/> added to the generations to drop, due after <see cref="MemoryEmbeddingReindexOptions.OldGenerationGrace"/>
    /// (an instance that still has the old profile cached reads the old collection for up to the cache lifetime, and a worker that was
    /// embedding when a run was cancelled may still write into the target). Unchanged when <paramref name="generation"/> is null.
    /// </summary>
    private MemoryEmbeddingState WithOptionalPurge(MemoryEmbeddingState state, int? generation)
        => generation is { } value ? state.WithPurge(new MemoryGenerationPurge(value, Now() + options.OldGenerationGrace)) : state;

    // ---- cancel ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Drops what a re-embedding built (its jobs and its collections) and ends the run as Cancelled. The cleanup comes first, so a failure
    /// leaves the run cancel-requested and the next pass repeats it. A backfill only stops: its queued jobs fill the active generation.
    /// </summary>
    private async Task CancelAsync(Held held, CancellationToken cancellationToken)
    {
        var run = held.Run;
        if (run.Mode == MemoryReindexMode.Reindex)
        {
            await jobs.DeleteForGenerationAsync(held.TenantId, run.Target.Generation, cancellationToken);
        }

        // The collections of the target generation are dropped by the purge the same write records (a worker that was embedding when the
        // run was cancelled may still write into it, so the drop is made after the grace and repeated until it succeeds).
        var saved = await SaveAsync(
            held,
            state => WithOptionalPurge(
                state with { Run = state.Run! with { State = MemoryReindexState.Cancelled, CompletedAt = Now() } },
                run.Mode == MemoryReindexMode.Reindex ? run.Target.Generation : null),
            lease: null,
            cancellationToken);
        if (saved)
        {
            resolver.Invalidate(held.TenantId);
            RecordEnded("cancelled", run.Mode);
            logger?.LogInformation("The memory embedding run {RunId} of tenant {TenantId} was cancelled.", run.Id, held.TenantId);
        }
    }

    /// <summary>
    /// Drops every generation of the states whose purge is due: the collection of each user that has a live memory, then the entry leaves the
    /// state. A failed drop keeps the entry (due again after <see cref="MemoryEmbeddingReindexOptions.PurgeRetryInterval"/>), so it is retried.
    /// </summary>
    private async Task ProcessDuePurgesAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<MemoryEmbeddingState> candidates;
        try
        {
            candidates = await states.ListWithPendingPurgesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The generations waiting to be dropped could not be read.");
            return;
        }

        foreach (var candidate in candidates)
        {
            var due = (candidate.PendingPurges ?? []).Where(purge => purge.NotBefore <= Now()).Select(purge => purge.Generation).ToArray();
            if (due.Length == 0)
            {
                continue;
            }

            var dropped = new HashSet<int>();
            foreach (var generation in due)
            {
                try
                {
                    await DeleteGenerationCollectionsAsync(candidate.TenantId, generation, cancellationToken);
                    dropped.Add(generation);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger?.LogWarning(
                        exception, "The vector collections (generation {Generation}) of tenant {TenantId} could not be dropped; it is retried.",
                        generation, candidate.TenantId);
                }
            }

            await RecordPurgeOutcomeAsync(candidate.TenantId, due, dropped, cancellationToken);
        }
    }

    private async Task RecordPurgeOutcomeAsync(string tenantId, int[] due, HashSet<int> dropped, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var fresh = await states.GetAsync(tenantId, cancellationToken);
            if (fresh is null)
            {
                return;
            }

            var now = Now();
            var next = (fresh.PendingPurges ?? [])
                .Where(purge => !dropped.Contains(purge.Generation))
                .Select(purge => due.Contains(purge.Generation) ? purge with { NotBefore = now + options.PurgeRetryInterval } : purge)
                .ToArray();
            if (await states.TryReplaceAsync(fresh with { PendingPurges = next.Length == 0 ? null : next, UpdatedAt = now }, fresh.UpdatedAt, cancellationToken))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Drops the collection of <paramref name="generation"/> of every user that has a live memory (the users come from a grouped count of the
    /// audit store, which is not capped; the vector store port cannot list collections). Every user is tried; the first failure is rethrown after.
    /// </summary>
    private async Task DeleteGenerationCollectionsAsync(string tenantId, int generation, CancellationToken cancellationToken)
    {
        if (writer is null)
        {
            return;
        }

        var users = await audit.CountLiveWritesAsync(tenantId, new MemoryMapQuery(null), MemoryMapGroupBy.User, cancellationToken);
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        foreach (var user in users.Groups)
        {
            try
            {
                await writer.DeleteGenerationAsync(tenantId, user.Key, generation, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception);
            }
        }

        failure?.Throw();
        await writer.DeleteTenantGenerationAsync(tenantId, generation, cancellationToken);
    }

    // ---- state writes ------------------------------------------------------------------------------------------------------

    /// <summary>Reads the state again and tells whether this instance still owns an active run with the same id.</summary>
    private async Task<bool> RefreshAsync(Held held, CancellationToken cancellationToken)
    {
        var fresh = await states.GetAsync(held.TenantId, cancellationToken);
        if (!Owns(held, fresh))
        {
            return false;
        }

        held.State = fresh!;
        return true;
    }

    private static bool Owns(Held held, MemoryEmbeddingState? fresh)
        => fresh?.Run is { IsActive: true } run
           && run.Id == held.Run.Id
           && run.LeaseUntil is { } lease
           && Math.Abs((lease - held.Lease).TotalSeconds) < 1;

    /// <summary>
    /// Writes the change of the state with a conditional replace. When another writer (the administrator's cancel or requeue, or an instance
    /// that took the run over) changed the state first, the state is read again and the change applied to it, unless the run is no longer
    /// ours. <paramref name="change"/> returns null to give up (the run was cancelled meanwhile). Returns false when nothing was written.
    /// </summary>
    private async Task<bool> SaveAsync(
        Held held, Func<MemoryEmbeddingState, MemoryEmbeddingState?> change, TimeSpan? lease, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var now = Now();
            var changed = change(held.State);
            if (changed?.Run is null)
            {
                return false;
            }

            var leaseUntil = now + (lease ?? options.LeaseDuration);
            var next = changed with
            {
                Run = changed.Run with { LeaseUntil = changed.Run.IsActive ? leaseUntil : null, UpdatedAt = now },
                UpdatedAt = now
            };
            if (await states.TryReplaceAsync(next, held.State.UpdatedAt, cancellationToken))
            {
                held.State = next;
                held.Lease = leaseUntil;
                return true;
            }

            var fresh = await states.GetAsync(held.TenantId, cancellationToken);
            if (!Owns(held, fresh))
            {
                return false;
            }

            held.State = fresh!;
        }

        return false;
    }

    private async Task PublishActiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var active = await states.ListWithRunsAsync([MemoryReindexState.Pending, MemoryReindexState.Running], cancellationToken);
            LariDiagnostics.SetMemoryReindexActive(active.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogDebug(exception, "The memory embedding run figures could not be read.");
        }
    }

    private static void RecordEnded(string outcome, MemoryReindexMode mode)
        => LariDiagnostics.MemoryReindexCompletedCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("mode", mode.ToString().ToLowerInvariant()));

    /// <summary>The clock reading with the precision every state store keeps (a millisecond), so the time of last change a writer got is the one the next replace expects.</summary>
    private DateTimeOffset Now()
    {
        var now = _clock.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }

    internal static string? EncodeCursor(MemoryMapCursor? cursor)
        => cursor is null ? null : $"{cursor.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{cursor.MemoryId}";

    internal static MemoryMapCursor? ParseCursor(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        var separator = text.IndexOf('|');
        return separator > 0
               && long.TryParse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
               && ticks > 0 && ticks <= DateTime.MaxValue.Ticks
            ? new MemoryMapCursor(new DateTimeOffset(ticks, TimeSpan.Zero), text[(separator + 1)..])
            : null;
    }
}
