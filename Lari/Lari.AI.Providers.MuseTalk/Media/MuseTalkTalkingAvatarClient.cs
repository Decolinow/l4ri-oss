using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.MuseTalk.Configuration;
using Lari.AI.Providers.MuseTalk.Exceptions;

namespace Lari.AI.Providers.MuseTalk.Media;

/// <summary>
/// Resumable client for the private MuseTalk 1.5 FastAPI service. Inputs are uploaded as bytes from tenant storage;
/// no source URL is handed to the WSL service. The service owns the GPU queue and serializes inference.
/// </summary>
public sealed class MuseTalkTalkingAvatarClient(MuseTalkOptions options, HttpClient httpClient) :
    ITalkingAvatarGenerationClient,
    IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>,
    ICancelableGenerationClient
{
    private const string ProviderName = "musetalk";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Submits the job, then polls the status every <see cref="MuseTalkOptions.PollIntervalSeconds"/> seconds, at most
    /// <see cref="MuseTalkOptions.TimeoutSeconds"/> divided by that interval times, and returns the video when the service
    /// reports completion. A failed or cancelled job throws <see cref="MuseTalkException"/>; running out of attempts throws one
    /// with code <c>job_still_processing</c> that is retryable and carries the job id, so the job can be resumed.
    /// </summary>
    /// <param name="request">The reference image or video, the audio and the optional duration; see <see cref="SubmitAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the wait; the job is not cancelled at the service.</param>
    /// <returns>The MP4 video with its content type, duration and the job id.</returns>
    public async Task<TalkingAvatarGenerationResult> GenerateAsync(
        TalkingAvatarGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var handle = await SubmitAsync(request, null, cancellationToken).ConfigureAwait(false);
        var attempts = Math.Max(1, options.TimeoutSeconds / Math.Max(1, options.PollIntervalSeconds));
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var status = await GetStatusAsync(handle, cancellationToken).ConfigureAwait(false);
            if (status.State == GenerationJobState.Completed)
            {
                return await GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
            }

            if (status.State == GenerationJobState.Failed)
            {
                throw new MuseTalkException(
                    status.FailureMessage ?? "MuseTalk inference failed.",
                    status.FailureCode ?? "inference_failed",
                    providerRequestId: handle.ProviderRequestId);
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
        }

        throw new MuseTalkException(
            "MuseTalk is still processing; resume the job with its provider request id.",
            "job_still_processing",
            retryable: true,
            providerRequestId: handle.ProviderRequestId);
    }

    /// <summary>
    /// Validates the request and uploads it as a multipart form to <c>POST v1/talking-avatar/jobs</c> of the service. Inputs
    /// are sent as bytes; URLs and script-only requests are refused with <see cref="ArgumentException"/>, as are a missing
    /// reference, a content type outside the supported image, video and audio lists, an input above
    /// <see cref="MuseTalkOptions.MaxInputBytes"/> (alone or combined) and a duration outside 1 to
    /// <see cref="MuseTalkOptions.MaxDurationSeconds"/>.
    /// </summary>
    /// <param name="request">The job to submit: audio bytes plus an image (used first) or a video reference.</param>
    /// <param name="idempotencyKey">Sent as the <c>Idempotency-Key</c> header when not blank.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A handle whose request id is the service job id (a GUID); its provider data holds the fps and, when known, the duration.</returns>
    /// <exception cref="MuseTalkException">The service is unreachable, answers with an error, or returns an invalid job id.</exception>
    public async Task<GenerationJobHandle> SubmitAsync(
        TalkingAvatarGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        Validate(request);
        using var timeout = CreateTimeout(cancellationToken);
        using var form = new MultipartFormDataContent();
        if (request.Image is { Length: > 0 })
        {
            AddFile(form, "reference_image", "reference-image", request.Image, request.ImageContentType!);
        }
        else
        {
            AddFile(form, "reference_video", "reference-video", request.Video!, request.VideoContentType!);
        }

        AddFile(form, "audio", "speech-audio", request.Audio!, request.AudioContentType!);
        AddField(form, "model_id", options.ModelId);
        AddField(form, "fps", options.FramesPerSecond.ToString(CultureInfo.InvariantCulture));
        if (request.DurationSeconds is { } duration)
        {
            AddField(form, "duration_seconds", duration.ToString(CultureInfo.InvariantCulture));
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint("v1/talking-avatar/jobs"))
        {
            Content = form
        };
        SetAuthorization(message);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            message.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey.Trim());
        }

        using var response = await SendAsync(message, timeout.Token).ConfigureAwait(false);
        var created = await ReadJsonAsync<JobCreated>(response, timeout.Token).ConfigureAwait(false);
        if (!Guid.TryParseExact(created.JobId, "D", out _))
        {
            throw new MuseTalkException("The local MuseTalk service returned an invalid job id.", "invalid_service_response");
        }

        var providerData = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fps"] = created.Fps.ToString(CultureInfo.InvariantCulture)
        };
        if (created.DurationSeconds is { } createdDuration)
        {
            providerData["duration_seconds"] = createdDuration.ToString(CultureInfo.InvariantCulture);
        }

        return new GenerationJobHandle(created.JobId, ProviderName, options.ModelId, providerData);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Calls <c>GET v1/jobs/{id}</c>. The handle must belong to MuseTalk and carry a GUID id, otherwise
    /// <see cref="ArgumentException"/> is thrown. The service states <c>completed</c>, <c>failed</c> and <c>cancelled</c> map to
    /// completed, failed (a cancelled job carries the code <c>cancelled</c>) and any other state is in progress; the note shows
    /// the stage and progress percentage.
    /// </remarks>
    public async Task<GenerationJobStatus> GetStatusAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        ValidateHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        using var message = new HttpRequestMessage(HttpMethod.Get, Endpoint($"v1/jobs/{Uri.EscapeDataString(handle.ProviderRequestId)}"));
        SetAuthorization(message);
        using var response = await SendAsync(message, timeout.Token).ConfigureAwait(false);
        var job = await ReadJsonAsync<JobStatus>(response, timeout.Token).ConfigureAwait(false);
        var note = job.Progress is { } progress
            ? $"{job.Stage ?? job.State} ({progress}%)"
            : job.Stage ?? job.State;

        return job.State.ToLowerInvariant() switch
        {
            "completed" => new GenerationJobStatus(GenerationJobState.Completed, Note: note),
            "failed" or "cancelled" => new GenerationJobStatus(
                GenerationJobState.Failed,
                job.ErrorCode ?? (job.State.Equals("cancelled", StringComparison.OrdinalIgnoreCase) ? "cancelled" : "inference_failed"),
                job.ErrorMessage ?? "MuseTalk inference failed.",
                note),
            _ => new GenerationJobStatus(GenerationJobState.InProgress, Note: note)
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Checks the job status first and throws <see cref="InvalidOperationException"/> unless it is completed, then downloads
    /// <c>GET v1/jobs/{id}/result</c>. A result that is empty, larger than <see cref="MuseTalkOptions.MaxResultBytes"/> or not an
    /// MP4 (no <c>ftyp</c> box) throws <see cref="MuseTalkException"/>. The duration comes from the service, else from the handle, else 0.
    /// </remarks>
    public async Task<TalkingAvatarGenerationResult> GetResultAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        ValidateHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        using var statusMessage = new HttpRequestMessage(HttpMethod.Get, Endpoint($"v1/jobs/{Uri.EscapeDataString(handle.ProviderRequestId)}"));
        SetAuthorization(statusMessage);
        using var statusResponse = await SendAsync(statusMessage, timeout.Token).ConfigureAwait(false);
        var job = await ReadJsonAsync<JobStatus>(statusResponse, timeout.Token).ConfigureAwait(false);
        if (!job.State.Equals("completed", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"MuseTalk job {handle.ProviderRequestId} is not completed (state {job.State}).");
        }

        using var resultMessage = new HttpRequestMessage(HttpMethod.Get, Endpoint($"v1/jobs/{Uri.EscapeDataString(handle.ProviderRequestId)}/result"));
        SetAuthorization(resultMessage);
        using var resultResponse = await SendAsync(resultMessage, timeout.Token).ConfigureAwait(false);
        if (resultResponse.Content.Headers.ContentLength is { } contentLength && contentLength > options.MaxResultBytes)
        {
            throw new MuseTalkException("The MuseTalk video exceeds the configured result size limit.", "result_too_large");
        }

        var content = await resultResponse.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        if (content.Length == 0 || content.LongLength > options.MaxResultBytes || !LooksLikeMp4(content))
        {
            throw new MuseTalkException("The local MuseTalk service returned an invalid MP4 result.", "invalid_result");
        }

        var contentType = resultResponse.Content.Headers.ContentType?.MediaType ?? "video/mp4";
        var duration = job.DurationSeconds
            ?? TryGetInt(handle.ProviderData, "duration_seconds")
            ?? 0;
        return new TalkingAvatarGenerationResult(
            new GeneratedTalkingAvatar(
                content,
                contentType,
                duration,
                handle.ProviderRequestId,
                Usage: new GenerationUsage(DurationSeconds: duration > 0 ? duration : null)),
            ProviderName,
            handle.ModelId ?? options.ModelId);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Calls <c>POST v1/jobs/{id}/cancel</c>. A 404 from the service is treated as already gone and is not an error; any other
    /// failure status throws <see cref="MuseTalkException"/>.
    /// </remarks>
    public async Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        ValidateHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint($"v1/jobs/{Uri.EscapeDataString(handle.ProviderRequestId)}/cancel"));
        SetAuthorization(message);
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, timeout.Token).ConfigureAwait(false);
    }

    private void Validate(TalkingAvatarGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (TalkingAvatarGenerationRequestValidator.Validate(request) is { } problem)
        {
            throw new ArgumentException(problem, nameof(request));
        }

        if (request.Image is null && request.Video is null)
        {
            throw new ArgumentException("MuseTalk requires a materialized image or video reference; remote source URLs are not accepted.", nameof(request));
        }

        if (request.Audio is not { Length: > 0 } || request.AudioContentType is null)
        {
            throw new ArgumentException("MuseTalk requires materialized audio bytes; script-only requests are not supported.", nameof(request));
        }

        if (request.AudioUri is not null || request.ScriptText is not null)
        {
            throw new ArgumentException("MuseTalk accepts an approved audio asset, not an audio URL or script.", nameof(request));
        }

        if (request.DurationSeconds is { } duration && (duration < 1 || duration > options.MaxDurationSeconds))
        {
            throw new ArgumentException($"MuseTalk duration must be between 1 and {options.MaxDurationSeconds} seconds.", nameof(request));
        }

        if (request.Image is { Length: > 0 })
        {
            EnsureMedia(request.ImageContentType, "image", ["image/jpeg", "image/png", "image/webp"]);
            EnsureSize(request.Image.LongLength);
        }
        else
        {
            EnsureMedia(request.VideoContentType, "video", ["video/mp4", "video/quicktime", "video/webm", "video/x-matroska"]);
            EnsureSize(request.Video!.LongLength);
        }

        EnsureMedia(request.AudioContentType, "audio", ["audio/mpeg", "audio/mp3", "audio/wav", "audio/x-wav", "audio/mp4", "audio/aac", "audio/ogg", "audio/flac", "audio/x-flac"]);
        EnsureSize(request.Audio.LongLength);
        var visualBytes = request.Image?.LongLength ?? request.Video?.LongLength ?? 0;
        if (visualBytes + request.Audio.LongLength > options.MaxInputBytes)
        {
            throw new ArgumentException($"The combined MuseTalk input exceeds {options.MaxInputBytes} bytes.", nameof(request));
        }
    }

    private void EnsureSize(long size)
    {
        if (size <= 0 || size > options.MaxInputBytes)
        {
            throw new ArgumentException($"A MuseTalk input exceeds the configured {options.MaxInputBytes}-byte limit.");
        }
    }

    private static void EnsureMedia(string? contentType, string kind, IReadOnlyCollection<string> allowed)
    {
        var normalized = contentType?.Split(';', 2)[0].Trim();
        if (normalized is null || !allowed.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"MuseTalk does not support the supplied {kind} content type.");
        }
    }

    private void ValidateHandle(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParseExact(handle.ProviderRequestId, "D", out _))
        {
            throw new ArgumentException("The generation handle does not belong to MuseTalk.", nameof(handle));
        }
    }

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        return timeout;
    }

    private string Endpoint(string relative)
    {
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("MuseTalk BaseUrl must be an absolute http or https URL.");
        }

        return new Uri(baseUri.ToString().TrimEnd('/') + "/" + relative.TrimStart('/'), UriKind.Absolute).AbsoluteUri;
    }

    private void SetAuthorization(HttpRequestMessage message)
    {
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MuseTalkException("The local MuseTalk request timed out.", "timeout", retryable: true);
        }
        catch (HttpRequestException exception)
        {
            throw new MuseTalkException("The local MuseTalk service is unavailable.", "service_unavailable", retryable: true, exception);
        }

        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return response;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var message = body.Length > 512 ? body[..512] : body;
        var retryable = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;
        throw new MuseTalkException(
            $"The MuseTalk service returned HTTP {(int)response.StatusCode}: {message}",
            response.StatusCode == HttpStatusCode.ServiceUnavailable ? "gpu_unavailable" : "service_error",
            retryable);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new MuseTalkException("The MuseTalk service returned an empty JSON response.", "invalid_service_response");
    }

    private static void AddFile(MultipartFormDataContent form, string fieldName, string fileBase, byte[] bytes, string contentType)
    {
        var extension = contentType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "video/webm" => ".webm",
            "video/x-matroska" => ".mkv",
            "audio/mpeg" or "audio/mp3" => ".mp3",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/mp4" => ".m4a",
            "audio/aac" => ".aac",
            "audio/ogg" => ".ogg",
            "audio/flac" or "audio/x-flac" => ".flac",
            _ => throw new ArgumentException("The media type has no supported MuseTalk file extension.", nameof(contentType))
        };
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        form.Add(content, fieldName, fileBase + extension);
    }

    private static void AddField(MultipartFormDataContent form, string name, string value)
        => form.Add(new StringContent(value), name);

    private static int? TryGetInt(IReadOnlyDictionary<string, string>? values, string key)
        => values is not null && values.TryGetValue(key, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? result
                : null;

    private static bool LooksLikeMp4(ReadOnlySpan<byte> content)
        => content.Length >= 12 && content.Slice(4, 4).SequenceEqual("ftyp"u8);

    private sealed record JobCreated(
        [property: JsonPropertyName("job_id")] string JobId,
        [property: JsonPropertyName("duration_seconds")] int? DurationSeconds,
        [property: JsonPropertyName("fps")] int Fps);

    private sealed record JobStatus(
        [property: JsonPropertyName("status")] string State,
        [property: JsonPropertyName("progress")] int? Progress,
        [property: JsonPropertyName("stage")] string? Stage,
        [property: JsonPropertyName("error_code")] string? ErrorCode,
        [property: JsonPropertyName("error_message")] string? ErrorMessage,
        [property: JsonPropertyName("duration_seconds")] int? DurationSeconds,
        [property: JsonPropertyName("fps")] int? Fps);
}
