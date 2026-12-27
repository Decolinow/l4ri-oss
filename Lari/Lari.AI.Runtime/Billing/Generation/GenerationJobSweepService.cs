using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>What one pass of <see cref="GenerationJobSweepService"/> did.</summary>
/// <param name="Fetched">Jobs the provider had finished: their result was fetched, so the real cost is recorded.</param>
/// <param name="Failed">Jobs the provider reported as failed.</param>
/// <param name="Unknown">Jobs closed as unknown because the provider could not say how they ended in time.</param>
/// <param name="StillPending">Overdue jobs left pending for the next pass.</param>
/// <param name="ProviderDataCleared">Jobs whose expired provider data was dropped.</param>
public sealed record GenerationJobSweepResult(int Fetched, int Failed, int Unknown, int StillPending, int ProviderDataCleared);

/// <summary>
/// Opt-in sweep (<c>Lari:Billing:GenerationJobs:Enabled</c>, off by default) of the generation jobs that were sent and never closed.
/// For each overdue pending job it asks the provider, through the client of the job's tenant and provider, how the job ended: a
/// finished job is fetched through the cost-recording client (so its real cost is recorded and the job closes as fetched), a failed
/// job closes as failed, and a job that cannot be resolved before <see cref="GenerationJobOptions.UnknownAfter"/> closes as unknown.
/// The encrypted provider data of the job is decrypted only to build the handle; it is never logged. Several replicas may run it:
/// closing a job and recording a cost per job id are both idempotent.
/// </summary>
public sealed class GenerationJobSweepService : BackgroundService
{
    private readonly IGenerationJobLedger _ledger;
    private readonly IServiceProvider _services;
    private readonly GenerationJobOptions _options;
    private readonly GenerationJobProviderDataProtector? _protector;
    private readonly TimeProvider _time;
    private readonly ILogger<GenerationJobSweepService>? _logger;

    /// <summary>Creates the sweep; the client providers are taken from <paramref name="services"/> when a job needs them.</summary>
    public GenerationJobSweepService(
        IGenerationJobLedger ledger,
        IServiceProvider services,
        GenerationJobOptions options,
        ISecretEncryptionService? encryption = null,
        TimeProvider? time = null,
        ILogger<GenerationJobSweepService>? logger = null)
    {
        _ledger = ledger;
        _services = services;
        _options = options;
        _protector = encryption is null ? null : new GenerationJobProviderDataProtector(encryption);
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.SweepEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(_options.EffectivePollInterval, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Sweeping the pending generation jobs failed.");
            }
        }
    }

    /// <summary>Makes one pass over the overdue pending jobs.</summary>
    public async Task<GenerationJobSweepResult> SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var cleared = await _ledger.ClearExpiredProviderDataAsync(now, cancellationToken).ConfigureAwait(false);
        var jobs = await _ledger.ListStalePendingAsync(now - _options.EffectiveMinAge, _options.EffectiveBatchSize, cancellationToken)
            .ConfigureAwait(false);
        int fetched = 0, failed = 0, unknown = 0, pending = 0;
        foreach (var job in jobs)
        {
            var outcome = await ResolveAsync(job, now, cancellationToken).ConfigureAwait(false);
            switch (outcome)
            {
                case GenerationJobLedgerState.Fetched: fetched++; break;
                case GenerationJobLedgerState.Failed: failed++; break;
                case GenerationJobLedgerState.Unknown: unknown++; break;
                default: pending++; break;
            }
        }

        return new GenerationJobSweepResult(fetched, failed, unknown, pending, cleared);
    }

    private async Task<GenerationJobLedgerState> ResolveAsync(GenerationJobRecord job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var overdueForGood = job.SubmittedAt + _options.EffectiveUnknownAfter <= now;
        var settled = GenerationJobLedgerState.Pending;
        try
        {
            var operations = await OperationsAsync(job, cancellationToken).ConfigureAwait(false);
            if (operations is not null)
            {
                var handle = new GenerationJobHandle(job.ProviderRequestId, job.ProviderName, job.ModelId, _protector?.Unprotect(job));
                var status = await operations.GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
                switch (status.State)
                {
                    case GenerationJobState.Completed:
                        // The cost-recording client records the real cost and closes the job; closing again below is harmless.
                        await operations.FetchAsync(handle, cancellationToken).ConfigureAwait(false);
                        settled = GenerationJobLedgerState.Fetched;
                        break;
                    case GenerationJobState.Failed:
                        settled = GenerationJobLedgerState.Failed;
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Only the type is logged: a provider message can carry a signed URL.
            _logger?.LogWarning(
                "Could not resolve the generation job {JobId} of tenant {TenantId} with provider {Provider} ({ExceptionType}).",
                job.ProviderRequestId, job.TenantId, job.ProviderName, exception.GetType().Name);
        }

        if (settled == GenerationJobLedgerState.Pending)
        {
            if (!overdueForGood)
            {
                return GenerationJobLedgerState.Pending;
            }

            settled = GenerationJobLedgerState.Unknown;
        }

        await _ledger.CloseAsync(job.TenantId, job.ProviderName, job.ProviderRequestId, settled, now, cancellationToken).ConfigureAwait(false);
        return settled;
    }

    private interface IJobOperations
    {
        Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken);

        Task FetchAsync(GenerationJobHandle handle, CancellationToken cancellationToken);
    }

    private sealed class Operations<TRequest, TResult>(IAsyncGenerationClient<TRequest, TResult> client) : IJobOperations
    {
        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => client.GetStatusAsync(handle, cancellationToken);

        public Task FetchAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => client.GetResultAsync(handle, cancellationToken);
    }

    private async Task<IJobOperations?> OperationsAsync(GenerationJobRecord job, CancellationToken cancellationToken)
    {
        switch (job.Kind)
        {
            case "video":
                var video = await ((IVideoGenerationClientProvider?)_services.GetService(typeof(IVideoGenerationClientProvider)))
                    .GetClientOrNullAsync(job, cancellationToken).ConfigureAwait(false);
                return video switch
                {
                    IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult> text => new Operations<VideoGenerationRequest, VideoGenerationResult>(text),
                    IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult> fromImage => new Operations<VideoImageGenerationRequest, VideoGenerationResult>(fromImage),
                    _ => null
                };
            case "avatar":
                var avatar = await ((ITalkingAvatarGenerationClientProvider?)_services.GetService(typeof(ITalkingAvatarGenerationClientProvider)))
                    .GetClientOrNullAsync(job, cancellationToken).ConfigureAwait(false);
                return avatar is IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult> avatarJobs
                    ? new Operations<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>(avatarJobs)
                    : null;
            case "image":
                var image = await ((IImageGenerationClientProvider?)_services.GetService(typeof(IImageGenerationClientProvider)))
                    .GetClientOrNullAsync(job, cancellationToken).ConfigureAwait(false);
                return image is IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult> imageJobs
                    ? new Operations<ImageGenerationRequest, ImageGenerationResult>(imageJobs)
                    : null;
            default:
                return null;
        }
    }
}

internal static class GenerationJobClientLookup
{
    public static async ValueTask<object?> GetClientOrNullAsync(
        this IVideoGenerationClientProvider? provider, GenerationJobRecord job, CancellationToken cancellationToken)
        => provider is null ? null : await provider.GetClientAsync(job.ProviderName, job.TenantId, cancellationToken).ConfigureAwait(false);

    public static async ValueTask<object?> GetClientOrNullAsync(
        this ITalkingAvatarGenerationClientProvider? provider, GenerationJobRecord job, CancellationToken cancellationToken)
        => provider is null ? null : await provider.GetClientAsync(job.ProviderName, job.TenantId, cancellationToken).ConfigureAwait(false);

    public static async ValueTask<object?> GetClientOrNullAsync(
        this IImageGenerationClientProvider? provider, GenerationJobRecord job, CancellationToken cancellationToken)
        => provider is null ? null : await provider.GetClientAsync(job.ProviderName, job.TenantId, cancellationToken).ConfigureAwait(false);
}
