using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>How a request to start a re-embedding ended.</summary>
public enum MemoryReindexStartOutcome
{
    /// <summary>A run was started.</summary>
    Started,

    /// <summary>A run of the tenant is Pending or Running.</summary>
    AlreadyRunning,

    /// <summary>The embedding of the policy is the recorded one (or no vector was written yet), so there is nothing to re-embed.</summary>
    NothingToReindex,

    /// <summary>A backfill needs an active vector tier.</summary>
    VectorTierInactive,

    /// <summary>Another writer changed the state of the tenant at the same moment; the caller may try again.</summary>
    Conflict
}

/// <summary>The answer of <see cref="IMemoryEmbeddingReindexAdmin.StartAsync"/>.</summary>
public sealed record MemoryReindexStartResult(MemoryReindexStartOutcome Outcome, MemoryReindexRun? Run = null, string? Message = null)
{
    /// <summary>Whether a run was started.</summary>
    public bool Started => Outcome == MemoryReindexStartOutcome.Started;
}

/// <summary>The jobs of the target generation of a run, counted by state. <see cref="Done"/> is derived (queued minus what is still open or dead), because finished jobs are purged after a day.</summary>
public sealed record MemoryReindexProgress(long Enqueued, int Pending, int Running, int Failed, int Dead, long Done, double Percent);

/// <summary>The vector queue of the tenant. The age of the oldest pending job is the one of the whole host (the job store keeps no per-tenant figure).</summary>
public sealed record MemoryVectorQueueFigures(
    int Pending, int Running, int Failed, int Dead, DateTimeOffset? OldestPendingHostWide, int DeadRetentionDays);

/// <summary>Everything the status screen shows about the embedding of a tenant.</summary>
public sealed record MemoryEmbeddingStatus(
    MemoryEmbeddingPolicyView Policy,
    MemoryReindexRun? Run,
    MemoryReindexProgress? Progress,
    MemoryVectorQueueFigures Queue);

/// <summary>The administration of the re-embedding runs of a tenant: start, cancel, requeue the failed jobs, and the status.</summary>
public interface IMemoryEmbeddingReindexAdmin
{
    /// <summary>
    /// Starts a run. A re-embedding goes to the embedding of <paramref name="embedding"/> when <paramref name="embeddingProvided"/> is true (and
    /// saves it into the tenant policy after the run is recorded; if that save fails the run is cancelled), else to the embedding of the saved
    /// policy. A backfill embeds into the active profile the memories whose write did not reach the vector tier and needs
    /// <paramref name="vectorTierActive"/>.
    /// </summary>
    ValueTask<MemoryReindexStartResult> StartAsync(
        string tenantId,
        MemoryReindexMode mode,
        MemoryEmbeddingPolicy? embedding,
        bool embeddingProvided,
        string startedBy,
        bool vectorTierActive,
        CancellationToken cancellationToken = default);

    /// <summary>Asks the active (or failed) run to stop. Returns the run, or null when the tenant has none that can be cancelled.</summary>
    ValueTask<MemoryReindexRun?> CancelAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Puts the failed and dead vector jobs back to pending (the listed ids, or the tenant's, at most <paramref name="limit"/>) and lets a run that stopped on dead jobs continue.</summary>
    ValueTask<(int Queued, bool RunResumed)> RequeueAsync(
        string tenantId, IReadOnlyCollection<string>? jobIds, int limit, CancellationToken cancellationToken = default);

    /// <summary>Returns the embedding status of the tenant.</summary>
    ValueTask<MemoryEmbeddingStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary><see cref="IMemoryEmbeddingReindexAdmin"/> over the durable embedding state, the vector job store and the tenant policy.</summary>
public sealed class MemoryEmbeddingReindexAdmin(
    IMemoryEmbeddingStateStore states,
    IMemoryVectorJobStore jobs,
    IMemoryPolicyStore policies,
    IMemoryEmbeddingProfileResolver resolver,
    IMemoryEmbeddingChangeGuard guard,
    TimeProvider? clock = null) : IMemoryEmbeddingReindexAdmin
{
    private const int WriteAttempts = 4;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<MemoryReindexStartResult> StartAsync(
        string tenantId,
        MemoryReindexMode mode,
        MemoryEmbeddingPolicy? embedding,
        bool embeddingProvided,
        string startedBy,
        bool vectorTierActive,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (mode == MemoryReindexMode.Backfill && !vectorTierActive)
        {
            return new(MemoryReindexStartOutcome.VectorTierInactive, Message: "The vector tier is not active for this tenant: enable a vector storage module first.");
        }

        var desired = MemoryEmbeddingChangeGuard.Normalize(embedding);
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            if (mode == MemoryReindexMode.Backfill)
            {
                // The first vector write records the profile; a backfill of a tenant that wrote none records it now.
                await resolver.ResolveAsync(tenantId, forWrite: true, cancellationToken);
            }

            var state = await states.GetAsync(tenantId, cancellationToken);
            if (state?.Run is { IsActive: true })
            {
                return new(MemoryReindexStartOutcome.AlreadyRunning, state.Run, "A re-embedding or backfill of this tenant is already running.");
            }

            var now = Now();
            MemoryReindexRun run;
            MemoryEmbeddingProfile? active = state?.Active;
            if (mode == MemoryReindexMode.Reindex)
            {
                var stored = (await policies.GetAsync(tenantId, cancellationToken)).Embedding;
                var wanted = resolver.ProfileOf(embeddingProvided ? desired : stored);
                if (active is null)
                {
                    return new(
                        MemoryReindexStartOutcome.NothingToReindex,
                        Message: "No vector of this tenant has been written yet: there is nothing to re-embed. The embedding is recorded at the first vector write and the policy can be changed freely until then.");
                }

                if (active.SameEmbedding(wanted))
                {
                    return new(
                        MemoryReindexStartOutcome.NothingToReindex,
                        Message: $"The embedding in use is already {active.Describe()}: nothing to re-embed.");
                }

                // A generation number is never reused: a cancelled run may have left a collection under its number.
                var generation = Math.Max(active.Generation, state?.Run?.Target.Generation ?? 0) + 1;
                run = new MemoryReindexRun(Guid.NewGuid().ToString("N"), mode, wanted with { Generation = generation }, MemoryReindexState.Pending, now, now, startedBy);
            }
            else
            {
                active ??= (await resolver.ResolveFreshAsync(tenantId, cancellationToken)).Profile;
                run = new MemoryReindexRun(Guid.NewGuid().ToString("N"), mode, active, MemoryReindexState.Pending, now, now, startedBy);
            }

            // A new run over a failed re-embedding abandons it: what it built (its collections and its jobs) is dropped, not left behind. The
            // generation goes into the durable purge list by the same write as the new run, and the jobs are removed once it is recorded.
            var abandoned = state?.Run is { State: MemoryReindexState.Failed, Mode: MemoryReindexMode.Reindex } failed
                ? failed.Target.Generation
                : (int?)null;
            var next = new MemoryEmbeddingState(tenantId, active, run, now) { PendingPurges = state?.PendingPurges };
            if (abandoned is { } abandonedGeneration)
            {
                next = next.WithPurge(new MemoryGenerationPurge(abandonedGeneration, now));
            }

            if (!await states.TryReplaceAsync(next, state?.UpdatedAt, cancellationToken))
            {
                continue;
            }

            if (abandoned is { } deadGeneration)
            {
                await jobs.DeleteForGenerationAsync(tenantId, deadGeneration, cancellationToken);
            }

            if (mode == MemoryReindexMode.Reindex && embeddingProvided)
            {
                if (!await SavePolicyAsync(tenantId, desired, startedBy, cancellationToken))
                {
                    // The run was recorded but the policy was not saved: no run may be left behind that points at a policy that was refused.
                    await CancelRecordedAsync(tenantId, run.Id, cancellationToken);
                    resolver.Invalidate(tenantId);
                    throw new InvalidOperationException("The memory policy of the tenant could not be saved; the re-embedding was not started.");
                }
            }

            resolver.Invalidate(tenantId);
            return new(MemoryReindexStartOutcome.Started, run);
        }

        return new(MemoryReindexStartOutcome.Conflict, Message: "The embedding state of this tenant changed at the same moment: try again.");
    }

    /// <summary>Saves the embedding choice into the tenant policy (the rest of the policy is kept). False when the store failed.</summary>
    private async Task<bool> SavePolicyAsync(string tenantId, MemoryEmbeddingPolicy embedding, string updatedBy, CancellationToken cancellationToken)
    {
        try
        {
            var current = await policies.GetAsync(tenantId, cancellationToken);
            if (MemoryEmbeddingChangeGuard.SamePolicy(current.Embedding, embedding))
            {
                return true;
            }

            await policies.UpsertAsync(
                current with { Embedding = embedding.IsDefault ? null : embedding, UpdatedAt = _clock.GetUtcNow(), UpdatedBy = updatedBy },
                cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task CancelRecordedAsync(string tenantId, string runId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var state = await states.GetAsync(tenantId, cancellationToken);
            if (state?.Run is not { } run || run.Id != runId || !run.IsActive)
            {
                return;
            }

            var now = Now();
            var cancelled = state with
            {
                Run = run with { State = MemoryReindexState.Cancelled, CompletedAt = now, UpdatedAt = now, LeaseUntil = null },
                UpdatedAt = now
            };
            if (await states.TryReplaceAsync(cancelled, state.UpdatedAt, cancellationToken))
            {
                return;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<MemoryReindexRun?> CancelAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var state = await states.GetAsync(tenantId, cancellationToken);
            if (state?.Run is not { } run || run.State is MemoryReindexState.Completed or MemoryReindexState.Cancelled)
            {
                return null;
            }

            if (run.CancelRequested)
            {
                return run;
            }

            var now = Now();
            // A run that stopped on dead jobs is not claimed any more: it becomes Running again, so the service cleans up and ends it as Cancelled.
            var requested = run with
            {
                CancelRequested = true,
                State = run.State == MemoryReindexState.Failed ? MemoryReindexState.Running : run.State,
                LeaseUntil = run.State == MemoryReindexState.Failed ? null : run.LeaseUntil,
                ErrorCode = null,
                UpdatedAt = now
            };
            if (await states.TryReplaceAsync(state with { Run = requested, UpdatedAt = now }, state.UpdatedAt, cancellationToken))
            {
                resolver.Invalidate(tenantId);
                return requested;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async ValueTask<(int Queued, bool RunResumed)> RequeueAsync(
        string tenantId, IReadOnlyCollection<string>? jobIds, int limit, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var resumed = false;
        // The run goes first: the worker finishes the jobs of a run that is not Running as skipped, so it must be Running before they are pending.
        for (var attempt = 0; attempt < WriteAttempts; attempt++)
        {
            var state = await states.GetAsync(tenantId, cancellationToken);
            if (state?.Run is not { State: MemoryReindexState.Failed, ErrorCode: MemoryEmbeddingReindexService.JobsDeadCode } run)
            {
                break;
            }

            var now = Now();
            var resume = run with
            {
                State = MemoryReindexState.Running,
                ErrorCode = null,
                CatchUpDone = false,
                CompletedAt = null,
                LeaseUntil = null,
                UpdatedAt = now
            };
            if (await states.TryReplaceAsync(state with { Run = resume, UpdatedAt = now }, state.UpdatedAt, cancellationToken))
            {
                resumed = true;
                resolver.Invalidate(tenantId);
                break;
            }
        }

        var queued = await jobs.RequeueAsync(tenantId, jobIds, limit, _clock.GetUtcNow(), cancellationToken);
        return (queued, resumed);
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEmbeddingStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var view = await guard.DescribeAsync(tenantId, cancellationToken);
        var run = (await states.GetAsync(tenantId, cancellationToken))?.Run;

        MemoryReindexProgress? progress = null;
        if (run is not null)
        {
            var counts = await jobs.CountAsync(tenantId, null, run.Target.Generation, cancellationToken);
            var open = counts.Get(MemoryVectorJobState.Pending) + counts.Get(MemoryVectorJobState.Running) + counts.Get(MemoryVectorJobState.Failed);
            var dead = counts.Get(MemoryVectorJobState.Dead);
            var done = Math.Max(0, run.Enqueued - open - dead);
            var percent = run.State == MemoryReindexState.Completed
                ? 100d
                : run.Enqueued > 0 ? Math.Round(100d * done / run.Enqueued, 1) : 0d;
            progress = new MemoryReindexProgress(
                run.Enqueued,
                counts.Get(MemoryVectorJobState.Pending),
                counts.Get(MemoryVectorJobState.Running),
                counts.Get(MemoryVectorJobState.Failed),
                dead,
                done,
                percent);
        }

        var all = await jobs.CountAsync(tenantId, null, null, cancellationToken);
        var (_, oldest) = await jobs.GetQueueStatsAsync(cancellationToken);
        var queue = new MemoryVectorQueueFigures(
            all.Get(MemoryVectorJobState.Pending),
            all.Get(MemoryVectorJobState.Running),
            all.Get(MemoryVectorJobState.Failed),
            all.Get(MemoryVectorJobState.Dead),
            oldest,
            (int)MemoryVectorJobRetention.Dead.TotalDays);
        return new MemoryEmbeddingStatus(view, run, progress, queue);
    }

    private DateTimeOffset Now()
    {
        var now = _clock.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
    }
}
