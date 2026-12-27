using System.Globalization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.HeyGen.Assets;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.HeyGen.Download;
using Lari.AI.Providers.HeyGen.Exceptions;
using Lari.AI.Providers.HeyGen.Video;

namespace Lari.AI.Providers.HeyGen.Media;

/// <summary>
/// HeyGen talking-avatar video: an image plus speech (an audio file, or a script with a voice) in, a lip-synced
/// video out. Besides the synchronous call it implements <see cref="IAsyncGenerationClient{TRequest, TResult}"/>, so a
/// submitted video can be checked and fetched later by its handle. The idempotency key of <c>SubmitAsync</c> is sent
/// as <c>Idempotency-Key</c>; the client never makes one up, so a replay after a restart must reuse the caller's key.
/// Image and audio given as bytes are uploaded as assets first; image and audio given as URLs are never uploaded.
/// </summary>
public sealed class HeyGenTalkingAvatarClient(HeyGenOptions options, HttpClient httpClient) :
    ITalkingAvatarGenerationClient,
    IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>,
    IDeletableGenerationClient
{
    private const string ProviderName = "heygen";

    // The model id of a video that names no engine: the catalog's price for HeyGen's default engine.
    private const string DefaultModelId = "heygen-video";
    private const int MaxScriptCharacters = 5000;
    private const string ResolutionNoteKey = "resolutionNote";
    private const string DurationKey = "durationSeconds";
    private const int DefaultDurationSeconds = 5;

    private static readonly string[] AllowedAspectRatios = ["16:9", "9:16"];
    private static readonly string[] AllowedResolutions = ["720p", "1080p"];
    private static readonly string[] AllowedFits = ["cover", "contain"];

    private readonly HeyGenVideoClient _videos = new(options, httpClient);
    private readonly HeyGenAssetClient _assets = new(options, httpClient);
    private readonly SafeMediaDownloader _downloader = new(HeyGenDownloadPolicy.From(options), httpClient);

    /// <summary>
    /// Submits the video, then polls the status every <see cref="HeyGenOptions.PollIntervalSeconds"/> seconds, at most
    /// <see cref="HeyGenOptions.MaxPollAttempts"/> times, and returns the downloaded result when HeyGen reports completion. A
    /// failed video throws <see cref="HeyGenException"/> (category <see cref="HeyGenErrorCategory.Unknown"/>) carrying the handle and the
    /// provider error code; running out of attempts throws one with <see cref="HeyGenException.IsOutcomeUnknown"/> set and the
    /// handle, so the video can still be fetched. No idempotency key is sent by this call.
    /// </summary>
    /// <param name="request">The image reference and the speech to animate; see <see cref="SubmitAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the wait; the video is not cancelled at HeyGen.</param>
    /// <returns>The video, with thumbnail and subtitle when HeyGen provided them.</returns>
    public async Task<TalkingAvatarGenerationResult> GenerateAsync(
        TalkingAvatarGenerationRequest request,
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
                catch (HeyGenException exception) when (IsTransient(exception) && ++failedChecks <= MaxTransientPollFailures)
                {
                    // One failed check among many must not abort a paid video.
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                switch (status.State)
                {
                    case GenerationJobState.Completed:
                        return await GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                    case GenerationJobState.Failed:
                        throw new HeyGenException(
                            $"The HeyGen video failed ({status.FailureCode}): {status.FailureMessage}",
                            HeyGenErrorCategory.Unknown,
                            errorCode: status.FailureCode,
                            handle: handle);
                }

                if (interval > TimeSpan.Zero)
                {
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (HeyGenException exception) when (exception.Handle is null)
        {
            // The video is submitted and billed: the caller needs its handle to fetch it instead of paying again.
            exception.Handle = handle;
            throw;
        }

        throw new HeyGenException(
            "The HeyGen video did not complete before the polling deadline; it can still be fetched with its handle.",
            HeyGenErrorCategory.Unknown,
            isOutcomeUnknown: true,
            innerException: new TimeoutException("HeyGen video did not complete before the polling deadline."),
            handle: handle);
    }

    private const int MaxTransientPollFailures = 3;

    private static bool IsTransient(HeyGenException exception)
        => exception.IsOutcomeUnknown || exception.Category
            is HeyGenErrorCategory.NotReady or HeyGenErrorCategory.RateLimited or HeyGenErrorCategory.Unavailable;

    /// <summary>
    /// Validates the request, uploads image or audio bytes as assets when needed and creates the video. A video reference, a
    /// script over 5000 characters, an unsupported aspect ratio, resolution or fit, a duration outside 1 to
    /// <see cref="HeyGenOptions.MaxDurationSeconds"/> and a stored avatar without <see cref="HeyGenOptions.EnablePersistentAvatars"/>
    /// are refused with <see cref="ArgumentException"/>; bytes while <see cref="HeyGenOptions.PreferAssetUpload"/> is off throw
    /// <see cref="NotSupportedException"/>. A script without a voice uses <see cref="HeyGenOptions.DefaultVoiceId"/>.
    /// </summary>
    /// <param name="request">The image (bytes or URL) or stored avatar, and the speech (audio bytes, audio URL, or a script with a voice).</param>
    /// <param name="idempotencyKey">Sent to HeyGen as <c>Idempotency-Key</c> on the create call; the client never makes one up, so a replay after a restart must pass the same key.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A handle whose request id is the HeyGen video id; its provider data holds the requested duration and a resolution note when there is one.</returns>
    public async Task<GenerationJobHandle> SubmitAsync(
        TalkingAvatarGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        request = Validate(request);
        var body = await BuildBodyAsync(request, idempotencyKey, cancellationToken).ConfigureAwait(false);
        var created = await _videos.CreateAsync(body, idempotencyKey, cancellationToken).ConfigureAwait(false);

        var data = new Dictionary<string, string>();
        if (request.DurationSeconds is { } duration)
        {
            data[DurationKey] = duration.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(created.ResolutionNote))
        {
            data[ResolutionNoteKey] = created.ResolutionNote;
        }

        return new GenerationJobHandle(created.VideoId, ProviderName, Engine(request) ?? DefaultModelId, data);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The handle must carry the provider name <c>heygen</c> and a video id, otherwise <see cref="ArgumentException"/> is thrown.
    /// </remarks>
    public async Task<GenerationJobStatus> GetStatusAsync(
        GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
        return reading.Status;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the video once and throws <see cref="InvalidOperationException"/> unless it is completed with a video URL. The video,
    /// and the thumbnail and subtitle when URLs are given, are downloaded within the download host allowlist, size limit and
    /// <see cref="HeyGenOptions.TimeoutSeconds"/>. The duration is the one HeyGen reports (rounded), else the one stored in the
    /// handle, else 0.
    /// </remarks>
    public async Task<TalkingAvatarGenerationResult> GetResultAsync(
        GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
        if (reading.Status.State == GenerationJobState.Completed && !Uri.TryCreate(reading.VideoUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("HeyGen reports the video as completed but returned no video URL; try again shortly.");
        }

        if (reading.Status.State != GenerationJobState.Completed || !Uri.TryCreate(reading.VideoUrl, UriKind.Absolute, out var videoUrl))
        {
            throw new InvalidOperationException(
                $"The HeyGen video is not completed (state {reading.Status.State}); the result cannot be fetched.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        var video = await _downloader.DownloadAsync(videoUrl, MediaKind.Video, timeout.Token).ConfigureAwait(false);
        // The thumbnail and the subtitle are extras of an already paid video: when one cannot be fetched or fails its checks (a GIF
        // thumbnail, a host outside the allowlist) the video is still returned without it.
        var thumbnail = await TryDownloadAsync(reading.ThumbnailUrl, MediaKind.Image, timeout.Token, cancellationToken).ConfigureAwait(false);
        var subtitle = await TryDownloadAsync(reading.SubtitleUrl, MediaKind.Subtitle, timeout.Token, cancellationToken).ConfigureAwait(false);

        // The length the provider reports wins, then the length of the file; the length that was asked for (or 5 seconds) is the
        // last resort and the result then says it is an estimate, instead of a zero that would price the video at nothing.
        int? reported = reading.DurationSeconds is > 0
            ? (int)Math.Max(1, Math.Round(reading.DurationSeconds.Value, MidpointRounding.AwayFromZero))
            : null;
        var fromFile = reported is null ? Mp4Duration.TryReadSeconds(video.Content) : null;
        var requested = handle.ProviderData is not null
            && handle.ProviderData.TryGetValue(DurationKey, out var stored)
            && int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : (int?)null;
        var measured = reported ?? fromFile;
        var duration = measured ?? requested ?? DefaultDurationSeconds;
        return new TalkingAvatarGenerationResult(
            new GeneratedTalkingAvatar(
                video.Content,
                video.ContentType,
                duration,
                handle.ProviderRequestId,
                Thumbnail: thumbnail?.Content,
                ThumbnailContentType: thumbnail?.ContentType,
                Subtitle: subtitle?.Content,
                SubtitleContentType: subtitle?.ContentType,
                Usage: reading.DurationSeconds is { } providerSeconds ? new GenerationUsage(DurationSeconds: providerSeconds) : null)
            {
                DurationIsEstimated = measured is null
            },
            ProviderName,
            handle.ModelId);
    }

    private async Task<DownloadedMedia?> TryDownloadAsync(
        string? url, MediaKind kind, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        try
        {
            return await _downloader.DownloadAsync(uri, kind, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidDataException or HttpRequestException or IOException or ArgumentException or InvalidOperationException
            || (exception is OperationCanceledException && !callerToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Permanently deletes the video and its files (<c>DELETE /v3/videos/{id}</c>). HeyGen documents no way to cancel a video,
    /// so one that is still being made is left alone and reported as <see cref="GenerationJobDeletion.JobActive"/>.
    /// </remarks>
    public async Task<GenerationJobDeletion> DeleteAsync(
        GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        try
        {
            var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
            if (reading.Status.State == GenerationJobState.InProgress)
            {
                return GenerationJobDeletion.JobActive;
            }

            await _videos.DeleteAsync(handle.ProviderRequestId, cancellationToken).ConfigureAwait(false);
        }
        catch (HeyGenException exception) when (exception.Category == HeyGenErrorCategory.NotFound)
        {
            // Already gone: the call can be repeated.
        }

        return GenerationJobDeletion.Deleted;
    }

    private Task<HeyGenVideoReading> ReadAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(handle.ProviderRequestId))
        {
            throw new ArgumentException("The handle does not belong to a HeyGen video.", nameof(handle));
        }

        string? note = null;
        handle.ProviderData?.TryGetValue(ResolutionNoteKey, out note);
        return _videos.GetAsync(handle.ProviderRequestId, note, cancellationToken);
    }

    private async Task<Dictionary<string, object>> BuildBodyAsync(
        TalkingAvatarGenerationRequest request, string? idempotencyKey, CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(request.AvatarId))
        {
            body["type"] = "avatar";
            body["avatar_id"] = request.AvatarId;
        }
        else
        {
            body["type"] = options.Mode;
            if (request.Image is { Length: > 0 })
            {
                var assetId = await UploadAsync(
                    request.Image, request.ImageContentType!, isImage: true, "image", idempotencyKey, cancellationToken).ConfigureAwait(false);
                body["image"] = new Dictionary<string, string> { ["type"] = "asset_id", ["asset_id"] = assetId };
            }
            else
            {
                body["image"] = new Dictionary<string, string> { ["type"] = "url", ["url"] = request.ImageUri! };
            }
        }

        if (request.Audio is { Length: > 0 })
        {
            body["audio_asset_id"] = await UploadAsync(
                request.Audio, request.AudioContentType!, isImage: false, "audio", idempotencyKey, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(request.AudioUri))
        {
            body["audio_url"] = request.AudioUri;
        }
        else
        {
            body["script"] = request.ScriptText!;
            body["voice_id"] = request.VoiceProfileId!;
        }

        body["aspect_ratio"] = request.AspectRatio ?? options.AspectRatio;
        body["resolution"] = request.Resolution ?? options.Resolution;
        body["fit"] = request.Fit ?? options.Fit;
        if (request.GenerateCaptions)
        {
            body["caption"] = new Dictionary<string, string> { ["file_format"] = "srt" };
        }

        // These are sent only when someone configured or asked for them: the accepted values depend on the account.
        if (Engine(request) is { } engine)
        {
            body["engine"] = new Dictionary<string, string> { ["type"] = engine };
        }

        var expressiveness = Configured(request.Expressiveness) ?? Configured(options.Expressiveness);
        if (expressiveness is not null)
        {
            body["expressiveness"] = expressiveness;
        }

        if (Configured(request.Prompt) is { } motionPrompt)
        {
            body["motion_prompt"] = motionPrompt;
        }

        return body;
    }

    private async Task<string> UploadAsync(
        byte[] content, string contentType, bool isImage, string what, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (!options.PreferAssetUpload)
        {
            throw new NotSupportedException(
                $"The {what} was given as bytes but asset upload is disabled (PreferAssetUpload); pass a URL instead.");
        }

        HeyGenAssetClient.EnsureWithinLimits(content, isImage, what);
        var extension = contentType.Contains('/') ? contentType[(contentType.IndexOf('/') + 1)..] : "bin";
        // Each upload derives its own key from the request key, so a replay uploads once and the create call keeps the original key.
        var uploadKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : $"{idempotencyKey}:upload-{what}";
        return await _assets.UploadAsync(content, contentType, $"{what}.{extension}", uploadKey, cancellationToken).ConfigureAwait(false);
    }

    private string? Engine(TalkingAvatarGenerationRequest request)
        => Configured(request.Engine) ?? Configured(options.Engine);

    private static string? Configured(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private TalkingAvatarGenerationRequest Validate(TalkingAvatarGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Video is not null || !string.IsNullOrWhiteSpace(request.VideoUri))
        {
            throw new ArgumentException("HeyGen accepts an image reference; video-reference lip sync is not supported by this adapter.", nameof(request));
        }

        var usesAvatar = !string.IsNullOrWhiteSpace(request.AvatarId);
        if (usesAvatar && !options.EnablePersistentAvatars)
        {
            throw new ArgumentException("A stored avatar needs EnablePersistentAvatars.", nameof(request));
        }

        if (request.ScriptText is not null
            && string.IsNullOrWhiteSpace(request.VoiceProfileId)
            && !string.IsNullOrWhiteSpace(options.DefaultVoiceId))
        {
            request = request with { VoiceProfileId = options.DefaultVoiceId };
        }

        // A stored avatar replaces the image source, so the generic image check gets a placeholder.
        var checkedRequest = usesAvatar && request.Image is null && string.IsNullOrWhiteSpace(request.ImageUri)
            ? request with { ImageUri = "https://stored-avatar.invalid/" }
            : request;
        if (TalkingAvatarGenerationRequestValidator.Validate(checkedRequest) is { } problem)
        {
            throw new ArgumentException(problem, nameof(request));
        }

        if (request.ScriptText is { Length: > MaxScriptCharacters })
        {
            throw new ArgumentException($"The script has more than {MaxScriptCharacters} characters.", nameof(request));
        }

        EnsureAllowed(request.AspectRatio ?? options.AspectRatio, AllowedAspectRatios, "aspect ratio");
        EnsureAllowed(request.Resolution ?? options.Resolution, AllowedResolutions, "resolution");
        EnsureAllowed(request.Fit ?? options.Fit, AllowedFits, "fit");
        if (request.DurationSeconds is { } duration && (duration < 1 || duration > options.MaxDurationSeconds))
        {
            throw new ArgumentException(
                $"The duration must be between 1 and {options.MaxDurationSeconds} seconds; got {duration}.", nameof(request));
        }

        return request;
    }

    private static void EnsureAllowed(string value, string[] allowed, string name)
    {
        if (!allowed.Contains(value, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"HeyGen does not support the {name} '{value}'. Supported: {string.Join(", ", allowed)}.");
        }
    }
}
