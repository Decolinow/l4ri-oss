using System.Globalization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.Fal.Download;
using Lari.AI.Providers.Fal.Exceptions;
using Lari.AI.Providers.Fal.Queue;

namespace Lari.AI.Providers.Fal.Media;

/// <summary>What fal answered to a cancel request.</summary>
public enum FalCancelOutcome
{
    /// <summary>The request was cancelled (200).</summary>
    Cancelled,

    /// <summary>Cancellation was requested and will take effect (202).</summary>
    CancellationRequested,

    /// <summary>The request had already finished (400).</summary>
    AlreadyCompleted,

    /// <summary>fal does not know the request (404).</summary>
    NotFound
}

/// <summary>
/// fal image-to-video through the queue API. The client implements the synchronous image-to-video call and
/// <see cref="IAsyncGenerationClient{TRequest, TResult}"/>: the handle of a submitted render carries the status,
/// response and cancel URLs fal returned, so any client instance can check and fetch the render later.
/// fal has no idempotency header, so the idempotency key of <c>SubmitAsync</c> is ignored. The start image must be a
/// short-lived signed https URL in <see cref="VideoImageGenerationRequest.ImageUri"/>; image bytes are never inlined.
/// </summary>
public sealed class FalKlingImageToVideoClient(FalOptions options, HttpClient httpClient) :
    IVideoGenerationClient,
    IImageToVideoGenerationClient,
    IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>,
    ICancelableGenerationClient
{
    private const string ProviderName = "fal";
    private const int DefaultDurationSeconds = 5;
    private const int MaxPromptCharacters = 2500;
    private readonly FalQueueClient _queue = new(options, httpClient);
    private readonly SafeMediaDownloader _downloader = new(FalDownloadPolicy.From(options), httpClient);

    /// <summary>Not supported: fal-media offers image-to-video only.</summary>
    /// <param name="request">Ignored.</param>
    /// <param name="cancellationToken">Ignored.</param>
    /// <returns>Never returns.</returns>
    /// <exception cref="NotSupportedException">Always.</exception>
    public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("fal-media supports image-to-video only.");

    /// <summary>
    /// Submits the render, then polls the status every <see cref="FalOptions.PollIntervalSeconds"/> seconds, at most
    /// <see cref="FalOptions.MaxPollAttempts"/> times, and returns the downloaded video when fal reports completion. A failed
    /// render throws <see cref="FalException"/> (category <see cref="FalErrorCategory.Unknown"/>) carrying the handle; running out of
    /// attempts throws one with <see cref="FalException.IsOutcomeUnknown"/> set and the handle, so the render can still be fetched.
    /// </summary>
    /// <param name="request">The prompt, the 5 or 10 second duration and the signed https URL of the start image; see <see cref="SubmitAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the wait; the render is then cancelled at fal as well, as a best effort with a short deadline.</param>
    /// <returns>The video bytes with their content type and duration.</returns>
    public async Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var handle = await SubmitAsync(request, null, cancellationToken).ConfigureAwait(false);
        var interval = TimeSpan.FromSeconds(Math.Max(0, options.PollIntervalSeconds));
        var failedChecks = 0;
        try
        {
            for (var attempt = 0; attempt < Math.Max(1, options.MaxPollAttempts); attempt++)
            {
                GenerationJobStatus status;
                try
                {
                    status = await GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
                    failedChecks = 0;
                }
                catch (FalException exception) when (IsTransient(exception) && ++failedChecks <= MaxTransientPollFailures)
                {
                    // One failed check among many must not abort a paid render.
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                switch (status.State)
                {
                    case GenerationJobState.Completed:
                        return await GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                    case GenerationJobState.Failed:
                        throw new FalException(
                            $"The fal render failed ({status.FailureCode}): {status.FailureMessage}",
                            FalErrorCategory.Unknown,
                            handle: handle);
                }

                if (interval > TimeSpan.Zero)
                {
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (FalException exception) when (exception.Handle is null)
        {
            // The render is submitted and billed: the caller needs its handle to fetch it instead of paying again.
            exception.Handle = handle;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody is waiting for this render any more: stop it at fal before leaving.
            await GenerationJobCancellation.TryCancelAsync(this, handle).ConfigureAwait(false);
            throw;
        }

        throw new FalException(
            "The fal render did not complete before the polling deadline; it can still be fetched with its handle.",
            FalErrorCategory.Unknown,
            isOutcomeUnknown: true,
            innerException: new TimeoutException("fal render did not complete before the polling deadline."),
            handle: handle);
    }

    /// <summary>
    /// Validates the request and submits it to the fal queue (<c>POST {BaseUrl}/{ModelId}</c>). The prompt may have up to 2500
    /// characters, the duration must be 5 or 10 seconds and not above <see cref="FalOptions.MaxDurationSeconds"/>, and
    /// <see cref="VideoImageGenerationRequest.ImageUri"/> must be an absolute https URL (image bytes are never sent inline).
    /// Violations throw <see cref="ArgumentException"/>. The negative prompt and the audio flag come from the request when it sets them, else from the options; the safety checker flag comes from the options. A seed or a frame rate is refused because fal Kling takes neither.
    /// </summary>
    /// <param name="request">The render to submit.</param>
    /// <param name="idempotencyKey">Ignored: fal has no idempotency header.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A handle that carries the status, response and cancel URLs fal returned and the requested duration, so any client can check or fetch the render later.</returns>
    public async Task<GenerationJobHandle> SubmitAsync(
        VideoImageGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        Validate(request);
        var submission = await _queue.SubmitAsync(
            new Dictionary<string, object>
            {
                ["prompt"] = request.Prompt,
                ["start_image_url"] = request.ImageUri!,
                ["duration"] = request.DurationSeconds.ToString(CultureInfo.InvariantCulture),
                ["negative_prompt"] = string.IsNullOrWhiteSpace(request.NegativePrompt) ? options.NegativePrompt : request.NegativePrompt,
                ["generate_audio"] = request.GenerateAudio ?? options.GenerateAudio,
                ["enable_safety_checker"] = options.EnableSafetyChecker
            },
            cancellationToken).ConfigureAwait(false);
        return new GenerationJobHandle(
            submission.RequestId,
            ProviderName,
            options.ModelId,
            new Dictionary<string, string>
            {
                ["statusUrl"] = submission.StatusUrl.ToString(),
                ["responseUrl"] = submission.ResponseUrl.ToString(),
                ["cancelUrl"] = submission.CancelUrl.ToString(),
                ["durationSeconds"] = request.DurationSeconds.ToString(CultureInfo.InvariantCulture)
            });
    }

    /// <inheritdoc />
    /// <remarks>
    /// The handle must come from this provider (it needs the <c>statusUrl</c> entry), otherwise <see cref="ArgumentException"/> is
    /// thrown. A completed answer that carries an error is reported as <see cref="GenerationJobState.Failed"/>; any other
    /// state that is not completed is <see cref="GenerationJobState.InProgress"/> with the fal status as note.
    /// </remarks>
    public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        => _queue.GetStatusAsync(Url(handle, "statusUrl"), cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// Checks the status first and throws <see cref="InvalidOperationException"/> unless the render is completed, then reads the
    /// video URL and downloads it under the download host allowlist, size limit and <see cref="FalOptions.TimeoutSeconds"/>.
    /// The duration of the result is read from the MP4 header; when that is not possible it is the one stored in the handle, or
    /// 5 seconds when the handle has none, and the result is marked as an estimate.
    /// </remarks>
    public async Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var responseUrl = Url(handle, "responseUrl");
        var status = await GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
        if (status.State != GenerationJobState.Completed)
        {
            throw new InvalidOperationException(
                $"The fal render is not completed (state {status.State}); the result cannot be fetched.");
        }

        var output = await _queue.GetResultAsync(responseUrl, cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        var media = await _downloader.DownloadAsync(output.Url, MediaKind.Video, timeout.Token).ConfigureAwait(false);
        // The length of the file wins; the duration stored in the handle is the one that was asked for; without either,
        // the shortest supported length is used and the result says it is an estimate.
        var fromFile = Mp4Duration.TryReadSeconds(media.Content);
        var requested = handle.ProviderData is not null
            && handle.ProviderData.TryGetValue("durationSeconds", out var stored)
            && int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : (int?)null;
        var duration = fromFile ?? requested ?? DefaultDurationSeconds;
        return new VideoGenerationResult(
            new GeneratedVideo(
                media.Content,
                media.ContentType,
                duration,
                handle.ProviderRequestId)
            {
                DurationIsEstimated = fromFile is null
            },
            ProviderName,
            handle.ModelId ?? options.ModelId);
    }

    /// <summary>Asks fal to cancel a submitted render and says what fal answered.</summary>
    public Task<FalCancelOutcome> CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
        => _queue.CancelAsync(Url(handle, "cancelUrl"), cancellationToken);

    /// <inheritdoc />
    Task ICancelableGenerationClient.CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
        => CancelAsync(handle, cancellationToken);

    private const int MaxTransientPollFailures = 3;

    private static bool IsTransient(FalException exception)
        => exception.IsOutcomeUnknown || exception.Category is FalErrorCategory.RateLimited or FalErrorCategory.Unavailable;

    private static string Url(GenerationJobHandle handle, string key)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase)
            || handle.ProviderData is null
            || !handle.ProviderData.TryGetValue(key, out var url)
            || string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException($"The handle does not belong to a fal render (missing {key}).", nameof(handle));
        }

        return url;
    }

    private void Validate(VideoImageGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Prompt.Length > MaxPromptCharacters)
        {
            throw new ArgumentException($"The prompt has more than {MaxPromptCharacters} characters.", nameof(request));
        }

        if (request.DurationSeconds is not (5 or 10) || request.DurationSeconds > options.MaxDurationSeconds)
        {
            throw new ArgumentException(
                $"fal video supports 5 or 10 seconds and at most {options.MaxDurationSeconds}; got {request.DurationSeconds}.",
                nameof(request));
        }

        if (request.Seed is not null || request.Fps is not null)
        {
            throw new ArgumentException("fal Kling video takes neither a seed nor a frame rate.", nameof(request));
        }

        if (!Uri.TryCreate(request.ImageUri, UriKind.Absolute, out var image) || image.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException(
                "fal needs a short-lived signed https URL of the start image in ImageUri.", nameof(request));
        }
    }
}
