using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Memory.Graph;

/// <summary>
/// Runs the extraction jobs: claims due jobs with a lease, extracts one memory at a time per slot, writes the derived graph and records
/// the outcome. Registered only when <c>Memory:Graph:Enabled</c> is true. Safe on every instance: the claim is an atomic lease, and an
/// expired lease is claimed again.
/// </summary>
/// <remarks>
/// The memory is read before the model call and again before the write, so a memory deleted while the call was running leaves nothing
/// behind. A budget that is used up marks the job skipped (not failed) so the cost guardrail is never retried into.
/// </remarks>
public sealed class MemoryGraphExtractionService(
    IMemoryGraphJobStore jobs,
    IMemoryGraphExtractor extractor,
    IMemoryService memories,
    IMemoryGraphStoreResolver stores,
    MemoryGraphOptions options,
    ILogger<MemoryGraphExtractionService>? logger = null,
    TimeProvider? clock = null,
    ITenantStore? tenants = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = TimeSpan.FromSeconds(Math.Max(1, options.Worker.PollSeconds));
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
                logger?.LogError(exception, "The memory graph extraction pass failed.");
            }

            if (worked == 0)
            {
                try
                {
                    await Task.Delay(poll, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>One pass: claims up to the concurrency of due jobs and processes them. Returns how many were processed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        await PublishQueueAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var claimed = await jobs.ClaimDueAsync(
            now, now.AddMinutes(Math.Max(1, options.Worker.LeaseMinutes)), Math.Max(1, options.Worker.MaxConcurrency), cancellationToken);
        if (claimed.Count == 0)
        {
            return 0;
        }

        await Task.WhenAll(claimed.Select(job => ProcessAsync(job, cancellationToken)));
        await PublishQueueAsync(cancellationToken);
        return claimed.Count;
    }

    private async Task PublishQueueAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (pending, oldest) = await jobs.GetQueueStatsAsync(cancellationToken);
            LariDiagnostics.SetMemoryGraphQueue(pending, oldest);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogDebug(exception, "The memory graph queue figures could not be read.");
        }
    }

    private async Task ProcessAsync(MemoryGraphJob job, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await ProcessCoreAsync(job, cancellationToken);
            LariDiagnostics.MemoryGraphJobDurationHistogram.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down: the lease expires and another pass picks the job up.
        }
        catch (Exception exception)
        {
            logger?.LogError(exception, "The memory graph job {JobId} failed unexpectedly.", job.Id);
            await FailAsync(job, MemoryGraphErrorCodes.StoreUnavailable, cancellationToken);
        }
    }

    private async Task ProcessCoreAsync(MemoryGraphJob job, CancellationToken cancellationToken)
    {
        var memory = await memories.GetAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken);
        if (memory is null)
        {
            await jobs.DeleteForMemoryAsync(job.TenantId, job.MemoryId, cancellationToken);
            return;
        }

        // An inactive tenant makes no model call. The job keeps its attempts and runs when the tenant is active again.
        if (await TenantActivity.IsInactiveAsync(tenants, job.TenantId, cancellationToken))
        {
            var held = _clock.GetUtcNow();
            await jobs.UpdateAsync(
                job with
                {
                    State = MemoryGraphJobState.Pending,
                    LeaseUntil = null,
                    NextAttemptAt = held + TenantActivity.DeferralDelay,
                    UpdatedAt = held
                },
                cancellationToken);
            return;
        }

        MemoryGraphStoreHandle? handle;
        try
        {
            handle = await stores.ResolveAsync(job.TenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The memory graph store of job {JobId} could not be resolved.", job.Id);
            await FailAsync(job, MemoryGraphErrorCodes.StoreUnavailable, cancellationToken);
            return;
        }

        if (handle is null)
        {
            await UpdateJobAsync(
                job with { State = MemoryGraphJobState.SkippedDisabled, ErrorCode = MemoryGraphErrorCodes.Disabled, UpdatedAt = _clock.GetUtcNow() },
                cancellationToken);
            return;
        }

        MemoryGraphExtraction extraction;
        try
        {
            using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(
                job.TenantId, job.UserId, job.SessionId, job.RunId, job.AgentId, AgentName: job.AgentName));
            extraction = await extractor.ExtractAsync(
                new MemoryGraphExtractionRequest(
                    job.TenantId, job.UserId, job.MemoryId, memory.Content, AgentId: job.AgentId, SessionId: job.SessionId, RunId: job.RunId),
                cancellationToken);
        }
        catch (MemoryGraphExtractionException exception)
        {
            await OnExtractionFailedAsync(job, exception.Code, cancellationToken);
            return;
        }

        // The memory may have been deleted while the model was working: write nothing then.
        if (await memories.GetAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken) is null)
        {
            await jobs.DeleteForMemoryAsync(job.TenantId, job.MemoryId, cancellationToken);
            await handle.Store.DeleteMemoryAsync(job.TenantId, job.UserId, job.MemoryId, cancellationToken);
            return;
        }

        var empty = extraction.Entities.Count == 0 && extraction.Relations.Count == 0;
        var now = _clock.GetUtcNow();
        try
        {
            await handle.Store.ReplaceMemoryGraphAsync(
                new MemoryGraphWrite(
                    job.TenantId,
                    job.UserId,
                    ToNode(memory, job, empty ? "empty" : "done"),
                    extraction.Entities,
                    extraction.Relations,
                    extractor.Version,
                    now),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "The memory graph store rejected the write of job {JobId}.", job.Id);
            await FailAsync(job, MemoryGraphErrorCodes.StoreUnavailable, cancellationToken);
            return;
        }

        RecordExtraction(extraction.Stats, extraction.Entities.Count, extraction.Relations.Count);
        await UpdateJobAsync(
            job with
            {
                State = empty ? MemoryGraphJobState.Empty : MemoryGraphJobState.Done,
                Attempts = job.Attempts + 1,
                ErrorCode = null,
                Counts = extraction.Stats,
                UpdatedAt = _clock.GetUtcNow()
            },
            cancellationToken);
    }

    private async ValueTask UpdateJobAsync(MemoryGraphJob job, CancellationToken cancellationToken)
    {
        await jobs.UpdateAsync(job, cancellationToken);
        LariDiagnostics.MemoryGraphJobsCounter.Add(
            1, new KeyValuePair<string, object?>("state", StateTag(job.State)));
    }

    private static string StateTag(MemoryGraphJobState state) => state switch
    {
        MemoryGraphJobState.SkippedBudget => "skipped_budget",
        MemoryGraphJobState.SkippedDisabled => "skipped_disabled",
        _ => state.ToString().ToLowerInvariant()
    };

    private static void RecordExtraction(ExtractionStats stats, int entities, int relations)
    {
        void Dropped(string reason, int count)
        {
            if (count > 0)
            {
                LariDiagnostics.MemoryGraphItemsDroppedCounter.Add(count, new KeyValuePair<string, object?>("reason", reason));
            }
        }

        Dropped("ungrounded", stats.DroppedUngrounded);
        Dropped("low_confidence", stats.DroppedLowConfidence);
        Dropped("type", stats.DroppedType);
        Dropped("incompatible", stats.DroppedIncompatible);
        Dropped("negated_or_hypothetical", stats.DroppedHypothetical);
        Dropped("unverified", stats.DroppedUnverified);
        if (entities > 0)
        {
            LariDiagnostics.MemoryGraphItemsPersistedCounter.Add(entities, new KeyValuePair<string, object?>("kind", "entity"));
        }

        if (relations > 0)
        {
            LariDiagnostics.MemoryGraphItemsPersistedCounter.Add(relations, new KeyValuePair<string, object?>("kind", "relation"));
        }
    }

    private static MemoryGraphMemoryNode ToNode(UserMemory memory, MemoryGraphJob job, string state)
        => new(
            memory.Id,
            memory.Category,
            memory.Importance,
            memory.CreatedAt,
            job.AgentId,
            job.AgentName,
            string.IsNullOrWhiteSpace(memory.SessionId) ? null : memory.SessionId,
            string.IsNullOrWhiteSpace(memory.RunId) ? null : memory.RunId,
            memory.Tags ?? [],
            memory.Content.Length <= 160 ? memory.Content : memory.Content[..160],
            MemoryGraphJobKeys.ContentHash(memory.Content),
            state);

    private Task OnExtractionFailedAsync(MemoryGraphJob job, string code, CancellationToken cancellationToken)
    {
        switch (code)
        {
            case MemoryGraphErrorCodes.Budget:
                return UpdateJobAsync(
                    job with { State = MemoryGraphJobState.SkippedBudget, Attempts = job.Attempts + 1, ErrorCode = code, UpdatedAt = _clock.GetUtcNow() },
                    cancellationToken).AsTask();
            case MemoryGraphErrorCodes.Disabled:
                return UpdateJobAsync(
                    job with { State = MemoryGraphJobState.SkippedDisabled, ErrorCode = code, UpdatedAt = _clock.GetUtcNow() },
                    cancellationToken).AsTask();
            default:
                return FailAsync(job, code, cancellationToken);
        }
    }

    private Task FailAsync(MemoryGraphJob job, string code, CancellationToken cancellationToken)
    {
        var attempts = job.Attempts + 1;
        var now = _clock.GetUtcNow();
        var dead = MemoryGraphErrorCodes.IsFinal(code) || attempts >= Math.Max(1, options.Worker.MaxAttempts);
        var delays = options.Worker.RetryDelayMinutes is { Length: > 0 } configured ? configured : [1];
        var delay = TimeSpan.FromMinutes(delays[Math.Min(attempts - 1, delays.Length - 1)]);
        return UpdateJobAsync(
            job with
            {
                State = dead ? MemoryGraphJobState.Dead : MemoryGraphJobState.Failed,
                Attempts = attempts,
                ErrorCode = code,
                NextAttemptAt = dead ? job.NextAttemptAt : now + delay,
                UpdatedAt = now
            },
            cancellationToken).AsTask();
    }
}

