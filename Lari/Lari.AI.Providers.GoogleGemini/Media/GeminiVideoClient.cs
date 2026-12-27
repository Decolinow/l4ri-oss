using System.Globalization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Wire;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>What the service answered to a cancel request.</summary>
public enum GeminiCancelOutcome
{
    /// <summary>The render was cancelled.</summary>
    Cancelled,

    /// <summary>The render had already finished or could not be cancelled any more.</summary>
    AlreadyCompleted,

    /// <summary>The service does not know the interaction.</summary>
    NotFound
}

/// <summary>
/// Gemini Omni video (text to video, image to video and subject references) through the Interactions API.
/// <para>
/// Two modes, chosen by <c>StoreInteractions</c>. With the default (off) the service stores nothing: <c>GenerateAsync</c>
/// and <c>GenerateFromImageAsync</c> make one synchronous call, and a timeout after the request left is
/// <see cref="GeminiException.IsOutcomeUnknown"/> without a handle, because the render cannot be found again and the API
/// documents no idempotency key (the call may have been billed; it is never replayed). With <c>StoreInteractions</c> on
/// (the host must allow it) the render runs in the background: <see cref="SubmitAsync(VideoGenerationRequest, string?, CancellationToken)"/>
/// returns a <see cref="GenerationJobHandle"/> whose <c>ProviderRequestId</c> is the interaction name, and any client instance
/// can check it, fetch it or cancel it later (<see cref="CancelAsync"/>). The idempotency key is ignored.
/// </para>
/// <para>
/// Defaults follow the operator ceilings: 720p and at most 10 seconds unless the host raised them. The result reports whether
/// the file has an audio track in <see cref="GeneratedVideo.HasAudioTrack"/> (read from the file, not assumed): the model
/// produces native audio and the API has no switch to turn it off, so <c>GenerateAudio</c> is not a promise of silence.
/// A caller that must not publish the model's audio removes the track downstream. The video file is downloaded through
/// <see cref="SafeMediaDownloader"/> and never kept as a provider URL.
/// </para>
/// </summary>
public sealed class GeminiVideoClient(GeminiOptions options, HttpClient httpClient) :
    IVideoGenerationClient,
    IImageToVideoGenerationClient,
    IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>,
    IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>,
    ICancelableGenerationClient
{
    private readonly GeminiRequestSender _sender = new(options, httpClient);
    private readonly SafeMediaDownloader _downloader = new(
        new SafeMediaDownloadPolicy("Gemini", options.AllowedDownloadHosts, options.MaxDownloadBytes),
        httpClient,
        request => AuthorizeDownload(options, request));

    /// <inheritdoc/>
    /// <remarks>Runs synchronously when <c>StoreInteractions</c> is off, otherwise submits a background render and polls it every <see cref="GeminiOptions.PollIntervalSeconds"/> up to <see cref="GeminiOptions.MaxPollAttempts"/> times. A request with an output storage URI is refused with <see cref="ArgumentException"/>.</remarks>
    public async Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
    {
        var call = Prepare(request, background: options.StoreInteractions);
        return await RunAsync(call, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Sends the image as the first frame. Runs synchronously or in the background according to <c>StoreInteractions</c>, as <see cref="GenerateAsync"/>.</remarks>
    public async Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request, CancellationToken cancellationToken = default)
    {
        var call = Prepare(request, background: options.StoreInteractions);
        return await RunAsync(call, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Always a background render; <paramref name="idempotencyKey"/> is ignored. Throws <see cref="NotSupportedException"/> unless <c>StoreInteractions</c> is enabled (by the host and the tenant).</remarks>
    public Task<GenerationJobHandle> SubmitAsync(
        VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        => SubmitAsync(Prepare(request, background: true), cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Always a background render with the image as the first frame; <paramref name="idempotencyKey"/> is ignored. Throws <see cref="NotSupportedException"/> unless <c>StoreInteractions</c> is enabled (by the host and the tenant).</remarks>
    public Task<GenerationJobHandle> SubmitAsync(
        VideoImageGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        => SubmitAsync(Prepare(request, background: true), cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Reads the interaction named by the handle once; no result is downloaded.</remarks>
    public async Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
        return new GenerationJobStatus(reading.State, reading.FailureCode, reading.FailureMessage);
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="InvalidOperationException"/> when the render is not completed. The video is downloaded through the safe downloader within the configured host and size limits.</remarks>
    public async Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
        if (reading.State != GenerationJobState.Completed)
        {
            throw new InvalidOperationException(
                $"The Gemini render is not completed (state {reading.State}); the result cannot be fetched.");
        }

        return await MaterializeAsync(reading, DurationOf(handle), handle.ModelId ?? options.VideoModel, handle, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    Task ICancelableGenerationClient.CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
        => CancelAsync(handle, cancellationToken);

    /// <summary>Asks the service to cancel a background render and says what the service answered.</summary>
    public async Task<GeminiCancelOutcome> CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        var id = IdOf(handle);
        var response = await _sender.SendAsync(
            () => _sender.Create(HttpMethod.Post, $"{GeminiVideoWire.CreatePath}/{id}/cancel", null, revision: true),
            options.TimeoutSeconds,
            64 * 1024,
            cancellationToken,
            status => status is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict
                or System.Net.HttpStatusCode.NotFound).ConfigureAwait(false);
        return response.Status switch
        {
            System.Net.HttpStatusCode.NotFound => GeminiCancelOutcome.NotFound,
            System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict => GeminiCancelOutcome.AlreadyCompleted,
            _ => GeminiCancelOutcome.Cancelled
        };
    }

    private GeminiVideoCall Prepare(VideoGenerationRequest request, bool background)
    {
        ArgumentNullException.ThrowIfNull(request);
        GeminiRules.Prompt(request.Prompt);
        GeminiRules.Duration(options, request.DurationSeconds);
        if (!string.IsNullOrWhiteSpace(request.OutputStorageUri))
        {
            throw new ArgumentException(
                "Gemini cannot write to an output storage URI; the module downloads the file and returns its bytes.", nameof(request));
        }

        return Finish(new GeminiVideoCall(
            request.Prompt,
            GeminiRules.VideoReferences(request.References),
            GeminiRules.VideoAspectRatio(request.AspectRatio),
            options.VideoResolution,
            request.DurationSeconds,
            background));
    }

    private GeminiVideoCall Prepare(VideoImageGenerationRequest request, bool background)
    {
        ArgumentNullException.ThrowIfNull(request);
        GeminiRules.Prompt(request.Prompt);
        GeminiRules.Duration(options, request.DurationSeconds);
        var image = GeminiRules.Inline(request.Image, request.ContentType);
        return Finish(new GeminiVideoCall(
            request.Prompt,
            [new GeminiVideoImage(image.ContentType, image.Content, GeminiVideoImageRole.FirstFrame)],
            GeminiRules.VideoAspectRatio(request.AspectRatio),
            options.VideoResolution,
            request.DurationSeconds,
            background));
    }

    private GeminiVideoCall Finish(GeminiVideoCall call)
    {
        if (GeminiTiers.VideoRank(options.VideoResolution) > GeminiTiers.VideoRank(options.MaxVideoResolution))
        {
            throw new ArgumentException(
                $"The video resolution {options.VideoResolution} is above the host ceiling; only the operator can raise it.", nameof(call));
        }

        return call;
    }

    private async Task<VideoGenerationResult> RunAsync(GeminiVideoCall call, CancellationToken cancellationToken)
    {
        if (call.Background)
        {
            return await RunInBackgroundAsync(call, cancellationToken).ConfigureAwait(false);
        }

        var reading = await CreateAsync(call, cancellationToken).ConfigureAwait(false);
        if (reading.State == GenerationJobState.Failed)
        {
            throw FailureOf(reading, null);
        }

        if (reading.State != GenerationJobState.Completed)
        {
            throw new GeminiException(
                GeminiErrorCategory.OutcomeUnknown,
                "Gemini answered a synchronous render before it finished and, with StoreInteractions off, it cannot be fetched later; it may have been billed.",
                isOutcomeUnknown: true);
        }

        return await MaterializeAsync(reading, call.DurationSeconds, options.VideoModel, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task<VideoGenerationResult> RunInBackgroundAsync(GeminiVideoCall call, CancellationToken cancellationToken)
    {
        var handle = await SubmitAsync(call, cancellationToken).ConfigureAwait(false);
        var interval = TimeSpan.FromSeconds(Math.Max(0, options.PollIntervalSeconds));
        try
        {
            for (var attempt = 0; attempt < Math.Max(1, options.MaxPollAttempts); attempt++)
            {
                var reading = await ReadAsync(handle, cancellationToken).ConfigureAwait(false);
                switch (reading.State)
                {
                    case GenerationJobState.Completed:
                        return await MaterializeAsync(
                            reading, call.DurationSeconds, options.VideoModel, handle, cancellationToken).ConfigureAwait(false);
                    case GenerationJobState.Failed:
                        throw FailureOf(reading, handle);
                }

                if (interval > TimeSpan.Zero)
                {
                    await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (GeminiException exception) when (exception.Handle is null)
        {
            exception.Handle = handle;
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Nobody is waiting for this render any more: stop it before leaving.
            await GenerationJobCancellation.TryCancelAsync(this, handle).ConfigureAwait(false);
            throw;
        }

        throw new GeminiException(
            GeminiErrorCategory.OutcomeUnknown,
            "The Gemini render did not complete before the polling deadline; it can still be fetched with its handle.",
            isOutcomeUnknown: true,
            innerException: new TimeoutException("Gemini render did not complete before the polling deadline."),
            handle: handle);
    }

    private async Task<GenerationJobHandle> SubmitAsync(GeminiVideoCall call, CancellationToken cancellationToken)
    {
        if (!options.StoreInteractions)
        {
            throw new NotSupportedException(
                "Background renders need StoreInteractions=true, which the service requires to keep the render (up to 55 days) and which "
                + "the host must allow (Lari:Providers:GoogleGemini:AllowStoreInteractions). GenerateAsync works without it.");
        }

        var reading = await CreateAsync(call, cancellationToken).ConfigureAwait(false);
        if (reading.State == GenerationJobState.Failed)
        {
            throw FailureOf(reading, null);
        }

        var id = GeminiRules.InteractionId(reading.Id)
            ?? throw new GeminiException(
                GeminiErrorCategory.InvalidResponse,
                "Gemini accepted the render but returned no usable interaction id; it may have been billed and cannot be found again.",
                isOutcomeUnknown: true);
        return new GenerationJobHandle(
            id,
            GeminiOptions.ProviderName,
            options.VideoModel,
            new Dictionary<string, string>
            {
                ["durationSeconds"] = call.DurationSeconds.ToString(CultureInfo.InvariantCulture),
                ["resolution"] = call.Resolution
            });
    }

    private async Task<GeminiVideoReading> CreateAsync(GeminiVideoCall call, CancellationToken cancellationToken)
    {
        var body = GeminiVideoWire.Build(options, call);
        if (body.Length > options.MaxRequestBytes)
        {
            throw new ArgumentException(
                $"The request is {body.Length} bytes, above the {options.MaxRequestBytes} byte cap; use fewer or smaller images.", nameof(call));
        }

        var response = await _sender.SendAsync(
            () => _sender.Create(HttpMethod.Post, GeminiVideoWire.CreatePath, body, revision: true),
            options.TimeoutSeconds,
            BodyLimit(),
            cancellationToken).ConfigureAwait(false);
        return GeminiVideoWire.Parse(response.Body);
    }

    private async Task<GeminiVideoReading> ReadAsync(GenerationJobHandle handle, CancellationToken cancellationToken)
    {
        var id = IdOf(handle);
        var response = await _sender.SendAsync(
            () => _sender.Create(HttpMethod.Get, $"{GeminiVideoWire.CreatePath}/{id}", null, revision: true),
            options.TimeoutSeconds,
            BodyLimit(),
            cancellationToken).ConfigureAwait(false);
        return GeminiVideoWire.Parse(response.Body);
    }

    private async Task<VideoGenerationResult> MaterializeAsync(
        GeminiVideoReading reading,
        int requestedSeconds,
        string modelId,
        GenerationJobHandle? handle,
        CancellationToken cancellationToken)
    {
        byte[] content;
        if (reading.VideoUri is not null)
        {
            content = await DownloadAsync(reading.VideoUri, handle, cancellationToken).ConfigureAwait(false);
        }
        else if (reading.InlineBase64 is not null)
        {
            content = DecodeInline(reading.InlineBase64);
        }
        else
        {
            throw new GeminiException(
                GeminiErrorCategory.NoOutput, "Gemini finished the render but returned no video.", handle: handle);
        }

        var probe = Mp4Probe.Read(content);
        var seconds = probe.DurationSeconds is > 0 ? (int)Math.Round(probe.DurationSeconds.Value) : requestedSeconds;
        var usage = (reading.Usage ?? new GenerationUsage()) with { DurationSeconds = seconds };
        return new VideoGenerationResult(
            new GeneratedVideo(
                content,
                "video/mp4",
                seconds,
                reading.Id ?? handle?.ProviderRequestId,
                SafetyResult: "not_blocked",
                Watermark: "SynthID",
                SourceUri: null,
                Usage: usage,
                HasAudioTrack: probe.HasAudioTrack)
            {
                DurationIsEstimated = probe.DurationSeconds is not > 0
            },
            GeminiOptions.ProviderName,
            modelId);
    }

    private async Task<byte[]> DownloadAsync(string value, GenerationJobHandle? handle, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "Gemini returned a video location that is not an absolute URL.", handle: handle);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        try
        {
            var media = await _downloader.DownloadAsync(uri, MediaKind.Video, deadline.Token).ConfigureAwait(false);
            return media.Content;
        }
        catch (InvalidDataException exception)
        {
            var message = GeminiErrorMapper.Redact(exception.Message, options.ApiKey);
            var category = message.Contains("maximum download size", StringComparison.Ordinal)
                ? GeminiErrorCategory.ResponseTooLarge
                : message.Contains("redirect", StringComparison.OrdinalIgnoreCase)
                    ? GeminiErrorCategory.RedirectRefused
                    : GeminiErrorCategory.InvalidResponse;
            throw new GeminiException(category, message, handle: handle);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GeminiException(
                GeminiErrorCategory.Unavailable, "The Gemini video download did not finish in time.", innerException: exception, handle: handle);
        }
        catch (HttpRequestException exception) when (exception is not GeminiException)
        {
            var status = exception.StatusCode is { } code ? (int)code : 0;
            var transient = status is 429 or >= 500 || status == 0;
            throw new GeminiException(
                transient ? GeminiErrorCategory.Unavailable : GeminiErrorCategory.InvalidResponse,
                GeminiErrorMapper.Redact(exception.Message, options.ApiKey),
                exception.StatusCode,
                handle: handle);
        }
    }

    private byte[] DecodeInline(string base64)
    {
        if (base64.Length / 4 * 3 > options.MaxInlineVideoBytes)
        {
            throw new GeminiException(
                GeminiErrorCategory.ResponseTooLarge,
                $"Gemini returned the video inline and it is larger than the {options.MaxInlineVideoBytes} byte cap for inline video; ask for a downloadable file.");
        }

        byte[] content;
        try
        {
            content = Convert.FromBase64String(base64);
        }
        catch (FormatException exception)
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "The inline video is not valid base64.", innerException: exception);
        }

        if (content.Length < 12 || content[4] != (byte)'f' || content[5] != (byte)'t' || content[6] != (byte)'y' || content[7] != (byte)'p')
        {
            throw new GeminiException(GeminiErrorCategory.InvalidResponse, "Gemini returned inline data that is not an MP4 file.");
        }

        return content;
    }

    private long BodyLimit() => options.MaxInlineVideoBytes / 3 * 4 + 64 * 1024;

    private static GeminiException FailureOf(GeminiVideoReading reading, GenerationJobHandle? handle)
        => new(
            reading.FailureCode == GeminiErrorCodes.SafetyBlocked ? GeminiErrorCategory.SafetyBlocked : GeminiErrorCategory.GenerationFailed,
            reading.FailureMessage ?? "The Gemini render failed.",
            handle: handle);

    private static string IdOf(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, GeminiOptions.ProviderName, StringComparison.OrdinalIgnoreCase)
            || GeminiRules.InteractionId(handle.ProviderRequestId) is not { } id)
        {
            throw new ArgumentException("The handle does not belong to a Gemini render.", nameof(handle));
        }

        return id;
    }

    private static int DurationOf(GenerationJobHandle handle)
        => handle.ProviderData is not null
            && handle.ProviderData.TryGetValue("durationSeconds", out var stored)
            && int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;

    // The key goes only to the API host itself. A download from any other allowlisted host, or after a redirect to one,
    // carries no credentials.
    private static void AuthorizeDownload(GeminiOptions options, HttpRequestMessage request)
    {
        if (request.RequestUri is { } uri
            && Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
            && string.Equals(uri.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            && uri.Port == baseUri.Port)
        {
            request.Headers.TryAddWithoutValidation("x-goog-api-key", options.ApiKey);
        }
    }
}
