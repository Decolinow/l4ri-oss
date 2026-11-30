using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// Wraps a generation client so that every successful call is costed and recorded through
/// <see cref="IGenerationUsageCapture"/>. The tenant-aware providers apply it where they hand a client out, so every consumer
/// (a tool, a controller, a worker) gets it.
/// <para>
/// A wrapper exposes exactly the optional capabilities its inner client has (<see cref="IImageEditingClient"/>,
/// <see cref="IImageToVideoGenerationClient"/>, <see cref="IAsyncGenerationClient{TRequest, TResult}"/>,
/// <see cref="ICancelableGenerationClient"/>), so <c>client as IImageEditingClient</c> still answers truthfully. A call is
/// recorded only after it returned a result; an exception or a cancellation records nothing. For a job-based client the cost is
/// recorded when the result is fetched, once per provider job id.
/// </para>
/// </summary>
public static class GenerationCostRecording
{
    /// <summary>True when <paramref name="client"/> is already a cost-recording wrapper (it is never wrapped twice).</summary>
    public static bool IsRecording(object client) => client is IRecordingClient;

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static IImageGenerationClient Wrap(IImageGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        var core = new RecordingCore(client, capture, tenantId, logger);
        var edit = client is IImageEditingClient;
        var job = client is IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>;
        return (edit, job) switch
        {
            (false, false) => new RecImage(core),
            (true, false) => new RecImageEdit(core),
            (false, true) => new RecImageJob(core),
            _ => new RecImageEditJob(core)
        };
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static ISpeechSynthesisClient Wrap(ISpeechSynthesisClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        return client is IRecordingClient ? client : new RecSpeech(new RecordingCore(client, capture, tenantId, logger));
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static IVideoGenerationClient Wrap(IVideoGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        var core = new RecordingCore(client, capture, tenantId, logger);
        var flags = (client is IImageToVideoGenerationClient ? 1 : 0)
            | (client is IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult> ? 2 : 0)
            | (client is IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult> ? 4 : 0)
            | (client is ICancelableGenerationClient ? 8 : 0);
        return flags switch
        {
            0 => new RecVideo0(core),
            1 => new RecVideo1(core),
            2 => new RecVideo2(core),
            3 => new RecVideo3(core),
            4 => new RecVideo4(core),
            5 => new RecVideo5(core),
            6 => new RecVideo6(core),
            7 => new RecVideo7(core),
            8 => new RecVideo8(core),
            9 => new RecVideo9(core),
            10 => new RecVideo10(core),
            11 => new RecVideo11(core),
            12 => new RecVideo12(core),
            13 => new RecVideo13(core),
            14 => new RecVideo14(core),
            _ => new RecVideo15(core)
        };
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static ITalkingAvatarGenerationClient Wrap(ITalkingAvatarGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        var core = new RecordingCore(client, capture, tenantId, logger);
        var job = client is IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>;
        var cancel = client is ICancelableGenerationClient;
        return (job, cancel) switch
        {
            (false, false) => new RecAvatar(core),
            (true, false) => new RecAvatarJob(core),
            (false, true) => new RecAvatarCancel(core),
            _ => new RecAvatarJobCancel(core)
        };
    }

    /// <summary>What every wrapper shares: the inner client and the one place that gates, calls and records.</summary>
    internal sealed class RecordingCore(object inner, IGenerationUsageCapture capture, string tenantId, ILogger? logger)
    {
        // Reference images of a submitted job, so the cost recorded when its result is fetched counts them. Process-local: a job
        // fetched after a restart has no entry and reports its input images as unknown.
        private readonly ConcurrentDictionary<string, int> _jobInputs = new();

        public object Inner => inner;

        public string TenantId => tenantId;

        public async Task<T> RunAsync<T>(Func<Task<T>> call, Func<T, GenerationCall?> describe, CancellationToken cancellationToken)
        {
            await capture.GateAsync(tenantId, cancellationToken).ConfigureAwait(false);
            var result = await call().ConfigureAwait(false);
            await CaptureAsync(() => describe(result)).ConfigureAwait(false);
            return result;
        }

        public async Task<GenerationJobHandle> SubmitJobAsync<TRequest, TResult>(
            TRequest request,
            string? idempotencyKey,
            CancellationToken cancellationToken)
        {
            await capture.GateAsync(tenantId, cancellationToken).ConfigureAwait(false);
            var handle = await ((IAsyncGenerationClient<TRequest, TResult>)inner)
                .SubmitAsync(request, idempotencyKey, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(handle?.ProviderRequestId))
            {
                var inputs = GenerationCalls.InputImages(request);
                if (inputs is { } count)
                {
                    if (_jobInputs.Count > 1000) _jobInputs.Clear();
                    _jobInputs[handle.ProviderRequestId] = count;
                }
            }

            return handle!;
        }

        public async Task<TResult> GetJobResultAsync<TRequest, TResult>(GenerationJobHandle handle, CancellationToken cancellationToken)
        {
            var result = await ((IAsyncGenerationClient<TRequest, TResult>)inner).GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
            await CaptureAsync(() =>
            {
                int? inputs = _jobInputs.TryGetValue(handle.ProviderRequestId, out var known) ? known : null;
                return GenerationCalls.ForJobResult(tenantId, result, handle, inputs);
            }).ConfigureAwait(false);
            return result;
        }

        private async Task CaptureAsync(Func<GenerationCall?> describe)
        {
            try
            {
                var call = describe();
                if (call is not null) await capture.CaptureAsync(call).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // The generation succeeded; a cost failure never fails it.
                logger?.LogWarning(exception, "Could not record the cost of a generation call for tenant {TenantId}.", tenantId);
                LariDiagnostics.RecordGenerationUsage("unknown", LariDiagnostics.GenerationOutcomeFailed);
            }
        }
    }

    internal interface IRecordingClient
    {
        RecordingCore Core { get; }
    }

    // Optional capabilities, implemented once as default interface members so a wrapper class only lists the ones its inner client has.
    internal interface IRecImageEditing : IImageEditingClient, IRecordingClient
    {
        Task<ImageGenerationResult> IImageEditingClient.EditAsync(ImageEditRequest request, CancellationToken cancellationToken)
        {
            var inner = (IImageEditingClient)Core.Inner;
            return Core.RunAsync(
                () => inner.EditAsync(request, cancellationToken),
                result => GenerationCalls.Image(Core.TenantId, result, inputImages: 1),
                cancellationToken);
        }
    }

    internal interface IRecImageToVideo : IImageToVideoGenerationClient, IRecordingClient
    {
        Task<VideoGenerationResult> IImageToVideoGenerationClient.GenerateFromImageAsync(
            VideoImageGenerationRequest request,
            CancellationToken cancellationToken)
        {
            var inner = (IImageToVideoGenerationClient)Core.Inner;
            return Core.RunAsync(
                () => inner.GenerateFromImageAsync(request, cancellationToken),
                result => GenerationCalls.Video(Core.TenantId, result, inputImages: 1),
                cancellationToken);
        }
    }

    internal interface IRecJobs<TRequest, TResult> : IAsyncGenerationClient<TRequest, TResult>, IRecordingClient
    {
        Task<GenerationJobHandle> IAsyncGenerationClient<TRequest, TResult>.SubmitAsync(
            TRequest request,
            string? idempotencyKey,
            CancellationToken cancellationToken)
            => Core.SubmitJobAsync<TRequest, TResult>(request, idempotencyKey, cancellationToken);

        Task<GenerationJobStatus> IAsyncGenerationClient<TRequest, TResult>.GetStatusAsync(
            GenerationJobHandle handle,
            CancellationToken cancellationToken)
            => ((IAsyncGenerationClient<TRequest, TResult>)Core.Inner).GetStatusAsync(handle, cancellationToken);

        Task<TResult> IAsyncGenerationClient<TRequest, TResult>.GetResultAsync(
            GenerationJobHandle handle,
            CancellationToken cancellationToken)
            => Core.GetJobResultAsync<TRequest, TResult>(handle, cancellationToken);
    }

    internal interface IRecCancel : ICancelableGenerationClient, IRecordingClient
    {
        Task ICancelableGenerationClient.CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => ((ICancelableGenerationClient)Core.Inner).CancelAsync(handle, cancellationToken);
    }

    private interface IImageJobs : IRecJobs<ImageGenerationRequest, ImageGenerationResult>;

    private interface IVideoJobs : IRecJobs<VideoGenerationRequest, VideoGenerationResult>;

    private interface IVideoImageJobs : IRecJobs<VideoImageGenerationRequest, VideoGenerationResult>;

    private interface IAvatarJobs : IRecJobs<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>;

    // The base of each kind: the synchronous call.
    private abstract class RecImageBase(RecordingCore core) : IImageGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
        {
            var inner = (IImageGenerationClient)core.Inner;
            return core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Image(core.TenantId, result, GenerationCalls.InputImages(request) ?? 0),
                cancellationToken);
        }
    }

    private sealed class RecImage(RecordingCore core) : RecImageBase(core);

    private sealed class RecImageEdit(RecordingCore core) : RecImageBase(core), IRecImageEditing;

    private sealed class RecImageJob(RecordingCore core) : RecImageBase(core), IImageJobs;

    private sealed class RecImageEditJob(RecordingCore core) : RecImageBase(core), IRecImageEditing, IImageJobs;

    private sealed class RecSpeech(RecordingCore core) : ISpeechSynthesisClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
        {
            var inner = (ISpeechSynthesisClient)core.Inner;
            return core.RunAsync(
                () => inner.SynthesizeAsync(request, cancellationToken),
                result => GenerationCalls.Speech(core.TenantId, result, request),
                cancellationToken);
        }
    }

    private abstract class RecVideoBase(RecordingCore core) : IVideoGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
        {
            var inner = (IVideoGenerationClient)core.Inner;
            return core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Video(core.TenantId, result, GenerationCalls.InputImages(request) ?? 0),
                cancellationToken);
        }
    }

    // Capability flags: 1 image to video, 2 jobs (text), 4 jobs (image), 8 cancel.
    private sealed class RecVideo0(RecordingCore core) : RecVideoBase(core);
    private sealed class RecVideo1(RecordingCore core) : RecVideoBase(core), IRecImageToVideo;
    private sealed class RecVideo2(RecordingCore core) : RecVideoBase(core), IVideoJobs;
    private sealed class RecVideo3(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoJobs;
    private sealed class RecVideo4(RecordingCore core) : RecVideoBase(core), IVideoImageJobs;
    private sealed class RecVideo5(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoImageJobs;
    private sealed class RecVideo6(RecordingCore core) : RecVideoBase(core), IVideoJobs, IVideoImageJobs;
    private sealed class RecVideo7(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoJobs, IVideoImageJobs;
    private sealed class RecVideo8(RecordingCore core) : RecVideoBase(core), IRecCancel;
    private sealed class RecVideo9(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IRecCancel;
    private sealed class RecVideo10(RecordingCore core) : RecVideoBase(core), IVideoJobs, IRecCancel;
    private sealed class RecVideo11(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoJobs, IRecCancel;
    private sealed class RecVideo12(RecordingCore core) : RecVideoBase(core), IVideoImageJobs, IRecCancel;
    private sealed class RecVideo13(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoImageJobs, IRecCancel;
    private sealed class RecVideo14(RecordingCore core) : RecVideoBase(core), IVideoJobs, IVideoImageJobs, IRecCancel;
    private sealed class RecVideo15(RecordingCore core) : RecVideoBase(core), IRecImageToVideo, IVideoJobs, IVideoImageJobs, IRecCancel;

    private abstract class RecAvatarBase(RecordingCore core) : ITalkingAvatarGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public Task<TalkingAvatarGenerationResult> GenerateAsync(TalkingAvatarGenerationRequest request, CancellationToken cancellationToken = default)
        {
            var inner = (ITalkingAvatarGenerationClient)core.Inner;
            return core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Avatar(core.TenantId, result),
                cancellationToken);
        }
    }

    private sealed class RecAvatar(RecordingCore core) : RecAvatarBase(core);

    private sealed class RecAvatarJob(RecordingCore core) : RecAvatarBase(core), IAvatarJobs;

    private sealed class RecAvatarCancel(RecordingCore core) : RecAvatarBase(core), IRecCancel;

    private sealed class RecAvatarJobCancel(RecordingCore core) : RecAvatarBase(core), IAvatarJobs, IRecCancel;
}

/// <summary>The kind, model, units and generation id of a result, as the cost recorder prices them.</summary>
internal static class GenerationCalls
{
    public static GenerationCall? Image(string tenantId, ImageGenerationResult result, int? inputImages)
        => result is null || result.Images.Count == 0
            ? null
            : new GenerationCall(
                "image",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForImages(result, inputImages ?? 0) with { InputImages = inputImages },
                result.Images.Select(image => image.ProviderRequestId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id)));

    public static GenerationCall? Speech(string tenantId, SpeechSynthesisResult result, SpeechSynthesisRequest request)
        => result is null
            ? null
            : new GenerationCall(
                "speech",
                tenantId,
                result.ProviderName,
                result.ModelId ?? request?.ModelId,
                GenerationUsageMeasures.ForSpeech(result, request),
                result.ProviderRequestId);

    public static GenerationCall? Video(string tenantId, VideoGenerationResult result, int? inputImages)
        => result?.Video is null
            ? null
            : new GenerationCall(
                "video",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForVideo(result.Video, inputImages ?? 0) with { InputImages = inputImages },
                result.Video.ProviderRequestId);

    public static GenerationCall? Avatar(string tenantId, TalkingAvatarGenerationResult result)
        => result?.Video is null
            ? null
            : new GenerationCall(
                "avatar",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForAvatar(result.Video),
                result.Video.ProviderRequestId);

    /// <summary>The call of a fetched job result, keyed by the provider's job id so fetching it twice records it once.</summary>
    public static GenerationCall? ForJobResult<TResult>(string tenantId, TResult result, GenerationJobHandle handle, int? inputImages)
    {
        var call = result switch
        {
            ImageGenerationResult image => Image(tenantId, image, inputImages),
            VideoGenerationResult video => Video(tenantId, video, inputImages),
            TalkingAvatarGenerationResult avatar => Avatar(tenantId, avatar),
            _ => null
        };
        return call is null
            ? null
            : call with
            {
                ModelId = call.ModelId ?? handle.ModelId,
                ProviderName = string.IsNullOrWhiteSpace(call.ProviderName) ? handle.ProviderName : call.ProviderName,
                GenerationId = handle.ProviderRequestId
            };
    }

    /// <summary>Reference or input images a request carries; <c>null</c> for a request kind that has none to count.</summary>
    public static int? InputImages<TRequest>(TRequest request)
        => request switch
        {
            ImageGenerationRequest image => CountImages(image.References),
            VideoGenerationRequest video => CountImages(video.References),
            VideoImageGenerationRequest => 1,
            ImageEditRequest => 1,
            _ => 0
        };

    private static int CountImages(IReadOnlyList<ReferenceAsset>? references)
        => references?.Count(reference => reference.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) ?? 0;
}
