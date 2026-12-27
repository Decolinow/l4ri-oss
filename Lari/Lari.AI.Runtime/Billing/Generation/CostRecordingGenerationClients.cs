using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Guardrails.Domain;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Billing.Generation;

/// <summary>
/// Wraps a generation client so that every successful call is costed and recorded through
/// <see cref="IGenerationUsageCapture"/>. The tenant-aware providers apply it where they hand a client out, so every consumer
/// (a tool, a controller, a worker) gets it.
/// <para>
/// A wrapper exposes exactly the optional capabilities its inner client has (<see cref="IImageEditingClient"/>,
/// <see cref="IImageToVideoGenerationClient"/>, <see cref="IAsyncGenerationClient{TRequest, TResult}"/>,
/// <see cref="ICancelableGenerationClient"/>, <see cref="IDeletableGenerationClient"/>, <see cref="IGenerationQueueStatus"/>), so <c>client as IImageEditingClient</c> still answers truthfully. A call is
/// recorded only after it returned a result; an exception or a cancellation records nothing. For a job-based client the cost is
/// recorded when the result is fetched, once per provider job id.
/// </para>
/// </summary>
public static partial class GenerationCostRecording
{
    /// <summary>True when <paramref name="client"/> is already a cost-recording wrapper (it is never wrapped twice).</summary>
    public static bool IsRecording(object client) => client is IRecordingClient;

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static IImageGenerationClient Wrap(IImageGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null, string? providerName = null, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        return SelectImage(client, new RecordingCore(client, capture, tenantId, logger, providerName, defaultModelId));
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static ISpeechSynthesisClient Wrap(ISpeechSynthesisClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null, string? providerName = null, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        return client is IRecordingClient ? client : new RecSpeech(new RecordingCore(client, capture, tenantId, logger, providerName, defaultModelId));
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant, under the kind <c>transcription</c>.</summary>
    public static ITranscriptionClient Wrap(ITranscriptionClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null, string? providerName = null, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        return client is IRecordingClient ? client : new RecTranscription(new RecordingCore(client, capture, tenantId, logger, providerName, defaultModelId));
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static IVideoGenerationClient Wrap(IVideoGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null, string? providerName = null, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        return SelectVideo(client, new RecordingCore(client, capture, tenantId, logger, providerName, defaultModelId));
    }

    /// <summary>Wraps the client so that the cost of its calls is captured for the tenant.</summary>
    public static ITalkingAvatarGenerationClient Wrap(ITalkingAvatarGenerationClient client, IGenerationUsageCapture capture, string tenantId, ILogger? logger = null, string? providerName = null, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(capture);
        if (client is IRecordingClient) return client;
        return SelectAvatar(client, new RecordingCore(client, capture, tenantId, logger, providerName, defaultModelId));
    }

    /// <summary>
    /// The model a provider module is configured with for a kind of generation (<c>ImageModel</c>, <c>VideoModel</c>, <c>SpeechModel</c>, else <c>Model</c>
    /// or <c>ModelId</c>; an avatar module may name it <c>Engine</c>), which a request that names no model runs with; <c>null</c> when the configuration has none.
    /// </summary>
    public static string? ConfiguredModel(IReadOnlyDictionary<string, string> config, string kind)
    {
        ArgumentNullException.ThrowIfNull(config);
        string[] keys = kind switch
        {
            "image" => ["ImageModel", "Model", "ModelId"],
            "video" => ["VideoModel", "Model", "ModelId"],
            "speech" => ["SpeechModel", "Model", "ModelId"],
            "transcription" => ["TranscriptionModel", "Model", "ModelId"],
            "avatar" => ["Model", "ModelId", "Engine"],
            _ => ["Model", "ModelId"]
        };
        foreach (var key in keys)
        {
            if (config.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)) return value.Trim();
        }

        return null;
    }

    /// <summary>What every wrapper shares: the inner client and the one place that gates, calls and records.</summary>
    internal sealed class RecordingCore(object inner, IGenerationUsageCapture capture, string tenantId, ILogger? logger, string? providerName = null, string? defaultModelId = null)
    {
        // Reference images of a submitted job, so the cost recorded when its result is fetched counts them. Process-local: a job
        // fetched after a restart has no entry and reports its input images as unknown.
        private readonly ConcurrentDictionary<string, int> _jobInputs = new();
        private readonly ConcurrentDictionary<string, string> _jobVariants = new();

        public object Inner => inner;

        public string TenantId => tenantId;

        public string? ProviderName => providerName;

        public string? DefaultModelId => defaultModelId;

        /// <summary>
        /// The request as the safety checks let it be sent: the prompt or the text to speak, with what must not leave hidden. A refused
        /// one ends the call here, before the provider is paid.
        /// </summary>
        public async ValueTask<TRequest> CheckAsync<TRequest>(TRequest request, CancellationToken cancellationToken)
        {
            if ((capture as DefaultGenerationUsageCapture)?.Guardrails?.Invoke() is not { } guardrails)
            {
                return request;
            }

            async ValueTask<string> Text(string value)
            {
                var decision = await guardrails.EvaluateAsync(
                    new GuardrailRequest(GuardrailStage.Input, value, tenantId), cancellationToken).ConfigureAwait(false);
                return decision.Withholds
                    ? throw new LariException(
                        LariErrorCategory.InvalidRequest, $"The text was refused by a safety check ({string.Join(", ", decision.ReasonCodes)}).")
                    : decision.Content;
            }

            object? checkedRequest = request switch
            {
                ImageGenerationRequest image => image with { Prompt = await Text(image.Prompt).ConfigureAwait(false) },
                ImageEditRequest edit => edit with { Prompt = await Text(edit.Prompt).ConfigureAwait(false) },
                VideoGenerationRequest video => video with { Prompt = await Text(video.Prompt).ConfigureAwait(false) },
                VideoImageGenerationRequest animation => animation with { Prompt = await Text(animation.Prompt).ConfigureAwait(false) },
                SpeechSynthesisRequest speech => speech with { Text = await Text(speech.Text).ConfigureAwait(false) },
                TalkingAvatarGenerationRequest avatar => avatar with
                {
                    ScriptText = avatar.ScriptText is { Length: > 0 } script ? await Text(script).ConfigureAwait(false) : avatar.ScriptText,
                    Prompt = avatar.Prompt is { Length: > 0 } direction ? await Text(direction).ConfigureAwait(false) : avatar.Prompt,
                },
                _ => request,
            };
            return (TRequest)checkedRequest!;
        }

        public async Task<T> RunAsync<T>(
            Func<Task<T>> call, Func<T, GenerationCall?> describe, CancellationToken cancellationToken, GenerationEstimate? estimate = null)
        {
            // The estimated cost is held while the provider works, and given back once the call is recorded or has failed.
            var admission = await capture.AdmitAsync(tenantId, estimate, cancellationToken).ConfigureAwait(false);
            try
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var result = await call().ConfigureAwait(false);
                var elapsed = (decimal)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                // A call on the operator's own hardware is costed by the time it took; job-based clients are not timed.
                await CaptureAsync(() =>
                {
                    var done = describe(result);
                    return done?.ProviderName is { } local && Application.DefaultMediaCostService.IsLocal(local)
                        ? done with { Measure = done.Measure with { ComputeSeconds = elapsed } }
                        : done;
                }).ConfigureAwait(false);
                return result;
            }
            finally
            {
                await capture.ReleaseAsync(admission).ConfigureAwait(false);
            }
        }

        public async Task<GenerationJobHandle> SubmitJobAsync<TRequest, TResult>(
            TRequest request,
            string? idempotencyKey,
            CancellationToken cancellationToken)
        {
            request = await CheckAsync(request, cancellationToken).ConfigureAwait(false);
            // The estimate is held only while the job is being sent: its real cost is recorded when the result is fetched.
            var admission = await capture.AdmitAsync(tenantId, GenerationCalls.Estimate(providerName, defaultModelId, request), cancellationToken).ConfigureAwait(false);
            GenerationJobHandle handle;
            try
            {
                handle = await ((IAsyncGenerationClient<TRequest, TResult>)inner)
                    .SubmitAsync(request, idempotencyKey, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await capture.ReleaseAsync(admission).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(handle?.ProviderRequestId))
            {
                var inputs = GenerationCalls.InputImages(request);
                if (inputs is { } count)
                {
                    if (_jobInputs.Count > 1000) _jobInputs.Clear();
                    _jobInputs[handle.ProviderRequestId] = count;
                }

                var variant = GenerationCalls.Variant(request);
                if (variant is not null)
                {
                    if (_jobVariants.Count > 1000) _jobVariants.Clear();
                    _jobVariants[handle.ProviderRequestId] = variant;
                }

                // The count also goes to the job ledger, so another instance or a restarted process can still cost the result.
                await capture.JobSubmittedAsync(new GenerationJobRecord(
                    tenantId,
                    handle.ProviderName,
                    handle.ProviderRequestId,
                    GenerationCalls.KindOf<TResult>(),
                    handle.ModelId,
                    inputs,
                    DateTimeOffset.UtcNow,
                    Quantity: GenerationCalls.Quantity(request),
                    Variant: variant),
                    handle.ProviderData).ConfigureAwait(false);
            }

            return handle!;
        }

        public async Task<TResult> GetJobResultAsync<TRequest, TResult>(GenerationJobHandle handle, CancellationToken cancellationToken)
        {
            var result = await ((IAsyncGenerationClient<TRequest, TResult>)inner).GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
            int? inputs = _jobInputs.TryGetValue(handle.ProviderRequestId, out var known) ? known : null;
            string? variant = _jobVariants.TryGetValue(handle.ProviderRequestId, out var knownVariant) ? knownVariant : null;
            if (inputs is null || variant is null)
            {
                var registered = await capture.FindJobAsync(tenantId, handle.ProviderName, handle.ProviderRequestId).ConfigureAwait(false);
                inputs ??= registered?.InputImages;
                variant ??= registered?.Variant;
            }

            await CaptureAsync(() => GenerationCalls.ForJobResult(tenantId, result, handle, inputs, variant)).ConfigureAwait(false);
            await capture.JobFetchedAsync(tenantId, handle.ProviderName, handle.ProviderRequestId).ConfigureAwait(false);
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
        async Task<ImageGenerationResult> IImageEditingClient.EditAsync(ImageEditRequest request, CancellationToken cancellationToken)
        {
            request = await Core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (IImageEditingClient)Core.Inner;
            return await Core.RunAsync(
                () => inner.EditAsync(request, cancellationToken),
                result => GenerationCalls.Image(Core.TenantId, result, inputImages: 1, GenerationCalls.Variant(request), GenerationCalls.InputMegapixels(request)),
                cancellationToken,
                GenerationCalls.Estimate(Core.ProviderName, Core.DefaultModelId, request));
        }
    }

    internal interface IRecImageToVideo : IImageToVideoGenerationClient, IRecordingClient
    {
        async Task<VideoGenerationResult> IImageToVideoGenerationClient.GenerateFromImageAsync(
            VideoImageGenerationRequest request,
            CancellationToken cancellationToken)
        {
            request = await Core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (IImageToVideoGenerationClient)Core.Inner;
            return await Core.RunAsync(
                () => inner.GenerateFromImageAsync(request, cancellationToken),
                result => GenerationCalls.Video(Core.TenantId, result, inputImages: 1, GenerationCalls.Variant(request)),
                cancellationToken,
                GenerationCalls.Estimate(Core.ProviderName, Core.DefaultModelId, request));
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

    internal interface IRecDelete : IDeletableGenerationClient, IRecordingClient
    {
        Task<GenerationJobDeletion> IDeletableGenerationClient.DeleteAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
            => ((IDeletableGenerationClient)Core.Inner).DeleteAsync(handle, cancellationToken);
    }

    internal interface IRecQueue : IGenerationQueueStatus, IRecordingClient
    {
        // A look at the queue generates nothing, so there is nothing to admit or record.
        Task<GenerationQueueHealth> IGenerationQueueStatus.GetQueueHealthAsync(CancellationToken cancellationToken)
            => ((IGenerationQueueStatus)Core.Inner).GetQueueHealthAsync(cancellationToken);
    }

    private interface IImageJobs : IRecJobs<ImageGenerationRequest, ImageGenerationResult>;

    private interface IVideoJobs : IRecJobs<VideoGenerationRequest, VideoGenerationResult>;

    private interface IVideoImageJobs : IRecJobs<VideoImageGenerationRequest, VideoGenerationResult>;

    private interface IAvatarJobs : IRecJobs<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>;

    // The base of each kind: the synchronous call.
    private abstract class RecImageBase(RecordingCore core) : IImageGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public async Task<ImageGenerationResult> GenerateAsync(ImageGenerationRequest request, CancellationToken cancellationToken = default)
        {
            request = await core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (IImageGenerationClient)core.Inner;
            return await core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Image(core.TenantId, result, GenerationCalls.InputImages(request) ?? 0, GenerationCalls.Variant(request), GenerationCalls.InputMegapixels(request)),
                cancellationToken,
                GenerationCalls.Estimate(core.ProviderName, core.DefaultModelId, request));
        }
    }

    private sealed class RecSpeech(RecordingCore core) : ISpeechSynthesisClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public async Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
        {
            request = await core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (ISpeechSynthesisClient)core.Inner;
            return await core.RunAsync(
                () => inner.SynthesizeAsync(request, cancellationToken),
                result => GenerationCalls.Speech(core.TenantId, result, request),
                cancellationToken,
                GenerationCalls.Estimate(core.ProviderName, core.DefaultModelId, request));
        }
    }

    private sealed class RecTranscription(RecordingCore core) : ITranscriptionClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
        {
            var inner = (ITranscriptionClient)core.Inner;
            return core.RunAsync(
                () => inner.TranscribeAsync(request, cancellationToken),
                result => GenerationCalls.Transcription(core.TenantId, result, request),
                cancellationToken);
        }
    }

    private abstract class RecVideoBase(RecordingCore core) : IVideoGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public async Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
        {
            request = await core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (IVideoGenerationClient)core.Inner;
            return await core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Video(core.TenantId, result, GenerationCalls.InputImages(request) ?? 0, GenerationCalls.Variant(request)),
                cancellationToken,
                GenerationCalls.Estimate(core.ProviderName, core.DefaultModelId, request));
        }
    }

    private abstract class RecAvatarBase(RecordingCore core) : ITalkingAvatarGenerationClient, IRecordingClient
    {
        public RecordingCore Core => core;

        public async Task<TalkingAvatarGenerationResult> GenerateAsync(TalkingAvatarGenerationRequest request, CancellationToken cancellationToken = default)
        {
            request = await core.CheckAsync(request, cancellationToken).ConfigureAwait(false);
            var inner = (ITalkingAvatarGenerationClient)core.Inner;
            return await core.RunAsync(
                () => inner.GenerateAsync(request, cancellationToken),
                result => GenerationCalls.Avatar(core.TenantId, result, GenerationCalls.Variant(request)),
                cancellationToken,
                GenerationCalls.Estimate(core.ProviderName, core.DefaultModelId, request));
        }
    }
}

/// <summary>The kind, model, units and generation id of a result, as the cost recorder prices them.</summary>
internal static class GenerationCalls
{
    public static GenerationCall? Image(string tenantId, ImageGenerationResult result, int? inputImages, string? variant = null, decimal? inputMegapixels = null)
        => result is null || result.Images.Count == 0
            ? null
            : new GenerationCall(
                "image",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForImages(result, inputImages ?? 0) with { InputImages = inputImages, InputMegapixels = inputMegapixels, Variant = variant },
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

    public static GenerationCall? Transcription(string tenantId, TranscriptionResult result, TranscriptionRequest request)
        => result is null
            ? null
            : new GenerationCall(
                "transcription",
                tenantId,
                result.ProviderName,
                result.ModelId ?? request?.ModelId,
                GenerationUsageMeasures.ForTranscription(result.DurationSeconds ?? 0, result.Usage),
                result.ProviderRequestId);

    public static GenerationCall? Video(string tenantId, VideoGenerationResult result, int? inputImages, string? variant = null)
        => result?.Video is null
            ? null
            : new GenerationCall(
                "video",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForVideo(result.Video, inputImages ?? 0) with { InputImages = inputImages, Variant = variant },
                result.Video.ProviderRequestId);

    public static GenerationCall? Avatar(string tenantId, TalkingAvatarGenerationResult result, string? variant = null)
        => result?.Video is null
            ? null
            : new GenerationCall(
                "avatar",
                tenantId,
                result.ProviderName,
                result.ModelId,
                GenerationUsageMeasures.ForAvatar(result.Video) with { Variant = variant },
                result.Video.ProviderRequestId);

    /// <summary>The call of a fetched job result, keyed by the provider's job id so fetching it twice records it once.</summary>
    public static GenerationCall? ForJobResult<TResult>(string tenantId, TResult result, GenerationJobHandle handle, int? inputImages, string? variant = null)
    {
        var call = result switch
        {
            ImageGenerationResult image => Image(tenantId, image, inputImages, variant),
            VideoGenerationResult video => Video(tenantId, video, inputImages, variant),
            TalkingAvatarGenerationResult avatar => Avatar(tenantId, avatar, variant),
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

    /// <summary>
    /// What a request is expected to consume, for the check before the call: images, seconds or characters it asks for, the model it names.
    /// A megapixel price cannot be estimated (the size is only known from the result), and a request that names no model has no estimate.
    /// </summary>
    public static GenerationEstimate? Estimate<TRequest>(string? providerName, string? defaultModelId, TRequest request)
        => request switch
        {
            ImageGenerationRequest image => new GenerationEstimate(
                "image", providerName, image.ModelId ?? defaultModelId, new MediaUsageMeasure(Images: Math.Max(1, image.Count), InputImages: CountImages(image.References), Variant: Variant(image))),
            ImageEditRequest edit => new GenerationEstimate(
                "image", providerName, defaultModelId, new MediaUsageMeasure(Images: Math.Max(1, edit.Count), InputImages: 1, Variant: Variant(edit))),
            SpeechSynthesisRequest speech => new GenerationEstimate(
                "speech", providerName, speech.ModelId ?? defaultModelId, new MediaUsageMeasure(Characters: speech.Text?.Length)),
            VideoGenerationRequest video => new GenerationEstimate(
                "video", providerName, defaultModelId, new MediaUsageMeasure(Seconds: video.DurationSeconds > 0 ? video.DurationSeconds : null, InputImages: CountImages(video.References), Variant: Variant(video))),
            VideoImageGenerationRequest video => new GenerationEstimate(
                "video", providerName, defaultModelId, new MediaUsageMeasure(Seconds: video.DurationSeconds > 0 ? video.DurationSeconds : null, InputImages: 1, Variant: Variant(video))),
            TalkingAvatarGenerationRequest avatar => new GenerationEstimate(
                "avatar", providerName, avatar.Engine ?? defaultModelId, new MediaUsageMeasure(Seconds: avatar.DurationSeconds is > 0 ? avatar.DurationSeconds : null, Variant: Variant(avatar))),
            _ => null
        };

    /// <summary>
    /// The pricing variant a request asks for (its resolution, and whether it asks for audio): <c>1080p+audio</c>, <c>2k</c>; <c>null</c> when it names none.
    /// A video request always says whether it wants audio; a request kind without a resolution or audio setting has no variant.
    /// </summary>
    public static string? Variant<TRequest>(TRequest request)
        => request switch
        {
            ImageGenerationRequest image => MediaVariants.For(image.Resolution),
            ImageEditRequest edit => MediaVariants.For(edit.Resolution),
            VideoGenerationRequest video => MediaVariants.For(video.Resolution, video.GenerateAudio),
            VideoImageGenerationRequest video => MediaVariants.For(video.Resolution, video.GenerateAudio),
            TalkingAvatarGenerationRequest avatar => MediaVariants.For(avatar.Resolution),
            _ => null
        };

    /// <summary>The kind a job result of type <typeparamref name="TResult"/> is recorded under.</summary>
    public static string KindOf<TResult>()
        => typeof(TResult) == typeof(VideoGenerationResult) ? "video"
            : typeof(TResult) == typeof(TalkingAvatarGenerationResult) ? "avatar"
            : "image";

    /// <summary>What a request asks for in the unit of its kind (seconds of video or avatar, number of images); <c>null</c> when it does not say.</summary>
    public static decimal? Quantity<TRequest>(TRequest request)
        => request switch
        {
            VideoGenerationRequest video => video.DurationSeconds > 0 ? video.DurationSeconds : null,
            VideoImageGenerationRequest video => video.DurationSeconds > 0 ? video.DurationSeconds : null,
            TalkingAvatarGenerationRequest avatar => avatar.DurationSeconds is > 0 ? avatar.DurationSeconds : null,
            ImageGenerationRequest image => image.Count > 0 ? image.Count : null,
            _ => null
        };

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

    /// <summary>The size of the input images a request carries, for a price per processed megapixel; <c>null</c> when it cannot be read.</summary>
    public static decimal? InputMegapixels<TRequest>(TRequest request)
        => request switch
        {
            ImageEditRequest edit => GenerationUsageMeasures.InputMegapixels([edit.Image]),
            ImageGenerationRequest image => GenerationUsageMeasures.InputMegapixels(
                [.. image.References.Where(IsImage).Select(reference => reference.Content)]),
            _ => null
        };

    private static bool IsImage(ReferenceAsset reference) => reference.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static int CountImages(IReadOnlyList<ReferenceAsset>? references)
        => references?.Count(IsImage) ?? 0;
}
