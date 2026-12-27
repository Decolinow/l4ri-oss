using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// Runs the vector jobs: the writes of saves whose embedding could not be made when the memory was saved (outbox), the backfill of
/// memories written before the vector tier was enabled and the writes into the target generation of a re-embedding. It claims due jobs
/// with a lease (safe on every instance), reads the memory again from the full-text tier (the job carries no memory text), embeds it with
/// the profile of the job's generation and upserts it into that generation's collection.
/// </summary>
/// <remarks>
/// The memory is read before the embedding and again after the upsert: a memory erased meanwhile ends the job as skipped and its point is
/// deleted again. A used-up budget reschedules the job without spending its normal attempts (a generous separate cap applies); a provider
/// or store error retries with exponential backoff up to <see cref="MemoryVectorJobOptions.MaxAttempts"/> and then the job is dead; a
/// configuration error (vector length, module not enabled) is dead at once. Only error codes are stored in the job, never memory text or
/// a provider message. With no vector tier wired (no writer) the worker does nothing.
/// </remarks>
public sealed class MemoryVectorJobWorker(
    IMemoryVectorJobStore jobs,
    IMemoryEmbeddingProfileResolver profiles,
    IMemoryVectorWriter? writer,
    IReadOnlyList<IMemoryBackend> memoryReaders,
    MemoryVectorJobOptions options,
    ILogger<MemoryVectorJobWorker>? logger = null,
    TimeProvider? clock = null,
    IMemoryAuditStore? audit = null,
    ITenantStore? tenants = null) : BackgroundService
{
    private static readonly TimeSpan QueueFiguresLifetime = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private DateTimeOffset _nextPurgeAt = DateTimeOffset.MinValue;
    private DateTimeOffset _queueFiguresAt = DateTimeOffset.MinValue;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (writer is null)
        {
            logger?.LogInformation("The memory vector job worker has no vector tier to write to and does nothing.");
            return;
        }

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
                logger?.LogError(exception, "The memory vector job pass failed.");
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

    /// <summary>One pass: purges what is past its retention (when due), claims due jobs and processes them. Returns how many were processed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (writer is null)
        {
            return 0;
        }

        await PurgeIfDueAsync(cancellationToken);
        await PublishQueueAsync(force: false, cancellationToken);
        var now = _clock.GetUtcNow();
        var claimed = await jobs.ClaimDueAsync(now, now + options.LeaseDuration, Math.Max(1, options.BatchSize), cancellationToken);
        if (claimed.Count == 0)
        {
            return 0;
        }

        using var slots = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency));
        await Task.WhenAll(claimed.Select(async job =>
        {
            await slots.WaitAsync(cancellationToken);
            try
            {
                await ProcessAsync(job, cancellationToken);
            }
            finally
            {
                slots.Release();
            }
        }));
        await PublishQueueAsync(force: true, cancellationToken);
        return claimed.Count;
    }

    private async Task PurgeIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (now < _nextPurgeAt)
        {
            return;
        }

        _nextPurgeAt = now + options.PurgeInterval;
        try
        {
            await jobs.PurgeAsync([MemoryVectorJobState.Dead], now - options.DeadRetention, cancellationToken);
            await jobs.PurgeAsync([MemoryVectorJobState.Done], now - options.DoneRetention, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The finished memory vector jobs could not be purged.");
        }
    }

    private async Task PublishQueueAsync(bool force, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (!force && now - _queueFiguresAt < QueueFiguresLifetime)
        {
            return;
        }

        _queueFiguresAt = now;
        try
        {
            var (pending, oldest) = await jobs.GetQueueStatsAsync(cancellationToken);
            LariDiagnostics.SetMemoryVectorQueue(pending, oldest);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogDebug(exception, "The memory vector queue figures could not be read.");
        }
    }

    private async Task ProcessAsync(MemoryVectorJob job, CancellationToken cancellationToken)
    {
        try
        {
            await ProcessCoreAsync(job, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: the lease expires and another pass picks the job up.
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "The memory vector job {JobId} failed unexpectedly.", job.Id);
            await FinishFailedAsync(job, MemoryVectorWriteDeferredException.ProviderError, final: false, budget: false, cancellationToken);
        }
    }

    private async Task ProcessCoreAsync(MemoryVectorJob job, CancellationToken cancellationToken)
    {
        UserMemory? memory;
        try
        {
            memory = await ReadMemoryAsync(job, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The memory of vector job {JobId} could not be read.", job.Id);
            await FinishFailedAsync(job, MemoryVectorWriteDeferredException.StoreUnavailable, final: false, budget: false, cancellationToken);
            return;
        }

        if (memory is null)
        {
            await SkipAsync(job, cancellationToken);
            return;
        }

        // An inactive tenant makes no paid call. The job keeps its attempts and runs when the tenant is active again.
        if (await TenantActivity.IsInactiveAsync(tenants, job.TenantId, cancellationToken))
        {
            var held = _clock.GetUtcNow();
            await jobs.UpdateAsync(
                job with { State = MemoryVectorJobState.Pending, NextAttemptAt = held + TenantActivity.DeferralDelay, UpdatedAt = held },
                cancellationToken);
            return;
        }

        var profile = await ProfileOfGenerationAsync(job, cancellationToken);
        if (profile is null)
        {
            // Another profile is in force now (the run was cancelled or finished, or the profile was replaced): nothing to write.
            await FinishAsync(job, MemoryVectorJobState.Done, "skipped", cancellationToken);
            return;
        }

        try
        {
            using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(
                job.TenantId, job.UserId, job.SessionId, job.RunId, job.AgentId, "memory", AgentName: job.AgentName));
            await writer!.SaveToGenerationAsync(memory, profile, cancellationToken);
        }
        catch (MemoryVectorWriteDeferredException deferred)
        {
            var budget = deferred.Reason == MemoryVectorWriteDeferredException.BudgetBlocked;
            logger?.LogWarning(
                deferred.InnerException ?? deferred, "The vector write of job {JobId} is deferred ({Reason}).", job.Id, deferred.Reason);
            await FinishFailedAsync(job, deferred.Reason, final: false, budget, cancellationToken);
            return;
        }
        catch (EmbeddingDimensionMismatchException exception)
        {
            logger?.LogError(exception, "The vector job {JobId} is dead: the embedding length does not match the collection.", job.Id);
            await FinishFailedAsync(job, "dimension_mismatch", final: true, budget: false, cancellationToken);
            return;
        }
        catch (ModuleNotEnabledException exception)
        {
            logger?.LogError(exception, "The vector job {JobId} is dead: its embedding module is not enabled for the tenant.", job.Id);
            await FinishFailedAsync(job, "module_not_enabled", final: true, budget: false, cancellationToken);
            return;
        }

        // The memory may have been erased while the embedding was made: remove the point again and write nothing more.
        try
        {
            if (await ReadMemoryAsync(job, cancellationToken) is null)
            {
                await writer.DeleteAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken);
                await FinishAsync(job, MemoryVectorJobState.Done, "skipped", cancellationToken);
                return;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The memory of vector job {JobId} could not be checked after the write.", job.Id);
            await FinishFailedAsync(job, MemoryVectorWriteDeferredException.StoreUnavailable, final: false, budget: false, cancellationToken);
            return;
        }

        // The audit entry says which tiers hold the memory (the memory map and its tier filter read it). A failure leaves the job
        // open: the upsert changes nothing the second time and the entry is written then.
        if (audit is not null)
        {
            try
            {
                await audit.MarkTierWrittenAsync(job.TenantId, job.MemoryId, MemoryTierKind.Vector, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger?.LogWarning(exception, "The vector tier of job {JobId} could not be recorded on the memory.", job.Id);
                await FinishFailedAsync(job, MemoryVectorWriteDeferredException.StoreUnavailable, final: false, budget: false, cancellationToken);
                return;
            }
        }

        await FinishAsync(job, MemoryVectorJobState.Done, "done", cancellationToken);
    }

    /// <summary>The memory is gone: no point may stay, and the job is finished.</summary>
    private async Task SkipAsync(MemoryVectorJob job, CancellationToken cancellationToken)
    {
        try
        {
            await writer!.DeleteAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The vector point of erased memory (job {JobId}) could not be removed.", job.Id);
            await FinishFailedAsync(job, MemoryVectorWriteDeferredException.StoreUnavailable, final: false, budget: false, cancellationToken);
            return;
        }

        await FinishAsync(job, MemoryVectorJobState.Done, "skipped", cancellationToken);
    }

    private async Task<UserMemory?> ReadMemoryAsync(MemoryVectorJob job, CancellationToken cancellationToken)
    {
        foreach (var reader in memoryReaders)
        {
            if (await reader.GetAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken) is { } memory)
            {
                return memory;
            }
        }

        return null;
    }

    /// <summary>The profile of the job's generation: the active one, or the target of a running re-embedding; null when neither is.</summary>
    private async Task<MemoryEmbeddingProfile?> ProfileOfGenerationAsync(MemoryVectorJob job, CancellationToken cancellationToken)
    {
        // A vector write records the profile when none is recorded yet, so the first write of a tenant fixes generation 0.
        var resolution = await profiles.ResolveAsync(job.TenantId, forWrite: true, cancellationToken);
        if (Match(resolution, job.Generation) is { } cached)
        {
            return cached;
        }

        // An answer from the cache may predate the start of a run: the decision to skip is taken on the stored state.
        return Match(await profiles.ResolveFreshAsync(job.TenantId, cancellationToken), job.Generation);
    }

    private static MemoryEmbeddingProfile? Match(MemoryEmbeddingResolution resolution, int generation)
        => resolution.Profile.Generation == generation
            ? resolution.Profile
            : resolution.RunTarget is { } target && target.Generation == generation ? target : null;

    private async Task FinishAsync(MemoryVectorJob job, MemoryVectorJobState state, string outcome, CancellationToken cancellationToken)
    {
        await jobs.UpdateAsync(
            job with { State = state, Attempts = job.Attempts + 1, ErrorCode = null, UpdatedAt = _clock.GetUtcNow() },
            cancellationToken);
        RecordOutcome(job, outcome);
    }

    private async Task FinishFailedAsync(MemoryVectorJob job, string code, bool final, bool budget, CancellationToken cancellationToken)
    {
        var attempts = job.Attempts + 1;
        var now = _clock.GetUtcNow();
        var cap = budget ? options.BudgetMaxAttempts : options.MaxAttempts;
        var dead = final || attempts >= Math.Max(1, cap);
        await jobs.UpdateAsync(
            job with
            {
                State = dead ? MemoryVectorJobState.Dead : MemoryVectorJobState.Failed,
                Attempts = attempts,
                ErrorCode = code,
                NextAttemptAt = dead ? job.NextAttemptAt : now + RetryDelay(attempts),
                UpdatedAt = now
            },
            cancellationToken);
        RecordOutcome(job, dead ? "dead" : "retry");
    }

    /// <summary>The delay before attempt number <paramref name="attempts"/> + 1: the base delay doubled for every earlier attempt, up to the maximum.</summary>
    private TimeSpan RetryDelay(int attempts)
    {
        var factor = Math.Pow(2, Math.Min(Math.Max(attempts - 1, 0), 20));
        var ticks = Math.Min(options.RetryMaxDelay.Ticks, options.RetryBaseDelay.Ticks * factor);
        return TimeSpan.FromTicks((long)ticks);
    }

    private static void RecordOutcome(MemoryVectorJob job, string outcome)
        => LariDiagnostics.MemoryVectorJobsCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("kind", job.Kind.ToString().ToLowerInvariant()));
}
