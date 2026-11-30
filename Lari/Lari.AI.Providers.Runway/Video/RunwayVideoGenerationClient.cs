using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Runway.Configuration;

namespace Lari.AI.Providers.Runway.Video;

/// <summary>
/// Runway video generation. Besides the synchronous <see cref="IVideoGenerationClient"/> calls it implements
/// <see cref="IAsyncGenerationClient{TRequest, TResult}"/> for text and image input: the task id of a submitted
/// render is returned as a <see cref="GenerationJobHandle"/>, so any client instance can check and fetch it later.
/// Runway has no documented idempotency header, so the idempotency key of <c>SubmitAsync</c> is ignored.
/// </summary>
public sealed class RunwayVideoGenerationClient(RunwayOptions options, HttpClient httpClient) :
    IVideoGenerationClient,
    IImageToVideoGenerationClient,
    IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>,
    IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>
{
    private const string ProviderName = "runway";
    private const string DurationKey = "durationSeconds";

    /// <summary>
    /// Creates a text-to-video task (<c>POST v1/text_to_video</c>), polls it and downloads the output, all inside one
    /// <see cref="RunwayOptions.TimeoutSeconds"/> deadline. A request with reference images is refused with
    /// <see cref="NotSupportedException"/>; a failed task throws <see cref="InvalidOperationException"/> and running out of polls a
    /// <see cref="TimeoutException"/>.
    /// </summary>
    /// <param name="request">The prompt, the aspect ratio (16:9 or 9:16, landscape when empty; any other value throws <see cref="ArgumentException"/>) and the duration, which is clamped to 2 to 10 seconds.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The downloaded video; its duration is the clamped value that was sent.</returns>
    public async Task<VideoGenerationResult> GenerateAsync(
        VideoGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildTextRequest(request);
        using var timeout = CreateTimeout(cancellationToken);
        return await CompleteTaskAsync(create, ClampDuration(request.DurationSeconds), timeout.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates an image-to-video task (<c>POST v1/image_to_video</c>) with the image inlined as a base64 data URI, polls it and
    /// downloads the output, all inside one <see cref="RunwayOptions.TimeoutSeconds"/> deadline.
    /// </summary>
    /// <param name="request">The prompt, the image bytes (a missing content type is sent as <c>image/png</c>), the aspect ratio and the duration, with the same rules as <see cref="GenerateAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The downloaded video; its duration is the clamped value that was sent.</returns>
    public async Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildImageRequest(request);
        using var timeout = CreateTimeout(cancellationToken);
        return await CompleteTaskAsync(create, ClampDuration(request.DurationSeconds), timeout.Token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Creates the text-to-video task and returns without polling. The idempotency key is ignored. The handle carries the task id
    /// and the clamped duration; the request rules are those of <see cref="GenerateAsync"/>.
    /// </remarks>
    public async Task<GenerationJobHandle> SubmitAsync(
        VideoGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildTextRequest(request);
        return await SubmitAsync(create, ClampDuration(request.DurationSeconds), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Creates the image-to-video task and returns without polling. The idempotency key is ignored. The handle carries the task id
    /// and the clamped duration; the request rules are those of <see cref="GenerateFromImageAsync"/>.
    /// </remarks>
    public async Task<GenerationJobHandle> SubmitAsync(
        VideoImageGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildImageRequest(request);
        return await SubmitAsync(create, ClampDuration(request.DurationSeconds), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the task once (<c>GET v1/tasks/{id}</c>). <c>SUCCEEDED</c> is completed, <c>FAILED</c> and <c>CANCELED</c> are failed (the
    /// status is the failure code and the failure text, bounded to 500 characters, the message), anything else is in progress.
    /// The handle must carry the provider name <c>runway</c> and a task id, otherwise <see cref="ArgumentException"/> is thrown.
    /// </remarks>
    public async Task<GenerationJobStatus> GetStatusAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        EnsureRunwayHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        var task = await ReadTaskAsync(handle.ProviderRequestId, timeout.Token).ConfigureAwait(false);
        return new GenerationJobStatus(task.State, task.FailureCode, task.FailureMessage);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the task and throws <see cref="InvalidOperationException"/> unless it succeeded with an output URL, then downloads
    /// that URL without the API key, only from an allowlisted host and within <see cref="RunwayOptions.MaxDownloadBytes"/>. The
    /// duration is the one stored in the handle (0 when it is missing).
    /// </remarks>
    public async Task<VideoGenerationResult> GetResultAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        EnsureRunwayHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        var task = await ReadTaskAsync(handle.ProviderRequestId, timeout.Token).ConfigureAwait(false);
        if (task.State != GenerationJobState.Completed || task.Output is null)
        {
            throw new InvalidOperationException(
                $"Runway task is not completed (state {task.State}); the result cannot be fetched.");
        }

        var duration = handle.ProviderData is not null
            && handle.ProviderData.TryGetValue(DurationKey, out var stored)
            && int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
        return await DownloadAsync(task.Output, handle.ProviderRequestId, duration, timeout.Token).ConfigureAwait(false);
    }

    private HttpRequestMessage BuildTextRequest(VideoGenerationRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.References.Count > 0)
        {
            throw new NotSupportedException(
                "Runway image-to-video references require a materialized data URI bridge; use the catalog provider for reference-conditioned video until it is configured.");
        }

        var create = new HttpRequestMessage(HttpMethod.Post, BuildUri("v1/text_to_video"));
        AddHeaders(create);
        create.Content = JsonContent.Create(new
        {
            model = options.Model,
            promptText = request.Prompt,
            ratio = MapRatio(request.AspectRatio),
            duration = ClampDuration(request.DurationSeconds)
        });
        return create;
    }

    private HttpRequestMessage BuildImageRequest(VideoImageGenerationRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Image is not { Length: > 0 })
        {
            throw new ArgumentException("Image-to-video input cannot be empty.", nameof(request));
        }

        var contentType = string.IsNullOrWhiteSpace(request.ContentType) ? "image/png" : request.ContentType;
        var dataUri = $"data:{contentType};base64,{Convert.ToBase64String(request.Image)}";
        var create = new HttpRequestMessage(HttpMethod.Post, BuildUri("v1/image_to_video"));
        AddHeaders(create);
        create.Content = JsonContent.Create(new
        {
            model = options.Model,
            promptImage = dataUri,
            promptText = request.Prompt,
            ratio = MapRatio(request.AspectRatio),
            duration = ClampDuration(request.DurationSeconds)
        });
        return create;
    }

    private async Task<GenerationJobHandle> SubmitAsync(
        HttpRequestMessage create,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(cancellationToken);
        var taskId = await CreateTaskAsync(create, timeout.Token).ConfigureAwait(false);
        return new GenerationJobHandle(
            taskId,
            ProviderName,
            options.Model,
            new Dictionary<string, string>
            {
                [DurationKey] = durationSeconds.ToString(CultureInfo.InvariantCulture)
            });
    }

    private static void EnsureRunwayHandle(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(handle.ProviderRequestId))
        {
            throw new ArgumentException("The handle does not belong to a Runway task.", nameof(handle));
        }
    }

    // The tenant timeout bounds one whole call (create, polling and download); the HttpClient itself has no timeout.
    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
        return timeout;
    }

    private async Task<VideoGenerationResult> CompleteTaskAsync(
        HttpRequestMessage create,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        var taskId = await CreateTaskAsync(create, cancellationToken).ConfigureAwait(false);
        var outputUri = await PollTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
        return await DownloadAsync(outputUri, taskId, durationSeconds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> CreateTaskAsync(HttpRequestMessage create, CancellationToken cancellationToken)
    {
        using var createResponse = await httpClient.SendAsync(
            create, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var createPayload = await createResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!createResponse.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Runway task creation failed ({(int)createResponse.StatusCode}): {Bounded(createPayload)}");
        }

        return JsonSerializer.Deserialize<RunwayTaskResponse>(createPayload)?.Id
            ?? throw new InvalidDataException("Runway did not return a task id.");
    }

    // One GET of the task. The output URL is returned only for a succeeded task.
    private async Task<RunwayTaskReading> ReadTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri($"v1/tasks/{Uri.EscapeDataString(taskId)}"));
        AddHeaders(request);
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Runway task polling failed ({(int)response.StatusCode}): {Bounded(payload)}");
        }

        var task = JsonSerializer.Deserialize<RunwayTaskStatus>(payload)
            ?? throw new InvalidDataException("Runway returned an invalid task status.");
        if (string.Equals(task.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
        {
            var output = task.Output?.FirstOrDefault()
                ?? throw new InvalidDataException("Runway succeeded without an output URL.");
            return new RunwayTaskReading(GenerationJobState.Completed, new Uri(output, UriKind.Absolute), task.Status, null, null);
        }

        if (string.Equals(task.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(task.Status, "CANCELED", StringComparison.OrdinalIgnoreCase))
        {
            return new RunwayTaskReading(
                GenerationJobState.Failed,
                null,
                task.Status,
                task.Status,
                string.IsNullOrWhiteSpace(task.Failure) ? null : Bounded(task.Failure));
        }

        return new RunwayTaskReading(GenerationJobState.InProgress, null, task.Status, null, null);
    }

    private async Task<Uri> PollTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Math.Max(1, options.MaxPollAttempts); attempt++)
        {
            var task = await ReadTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (task.State == GenerationJobState.Completed)
            {
                return task.Output!;
            }

            if (task.State == GenerationJobState.Failed)
            {
                throw new InvalidOperationException($"Runway task ended with status {task.Status}.");
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Runway task did not complete before the polling deadline.");
    }

    private async Task<VideoGenerationResult> DownloadAsync(
        Uri outputUri,
        string taskId,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        // The output URL is a CDN link taken from the task response. It is fetched without the API key, only from an
        // allowlisted https host, with at most one checked redirect, a size cap, and an MP4 signature check.
        var media = await new SafeMediaDownloader(
                new SafeMediaDownloadPolicy("Runway", options.DownloadHostAllowlist, options.MaxDownloadBytes), httpClient)
            .DownloadAsync(outputUri, MediaKind.Video, cancellationToken).ConfigureAwait(false);

        return new VideoGenerationResult(
            new GeneratedVideo(media.Content, media.ContentType, durationSeconds, taskId),
            ProviderName,
            options.Model);
    }

    private void AddHeaders(HttpRequestMessage request)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        request.Headers.TryAddWithoutValidation("X-Runway-Version", options.ApiVersion);
    }

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    /// <summary>Runway accepts 2 to 10 seconds; the value that is sent is also the value that is reported.</summary>
    private static int ClampDuration(int requestedSeconds) => Math.Clamp(requestedSeconds, 2, 10);

    /// <summary>
    /// Maps the supported aspect ratios to Runway's pixel ratios. A missing ratio is landscape; any other value is
    /// refused instead of being silently turned into landscape.
    /// </summary>
    private static string MapRatio(string? ratio)
        => string.IsNullOrWhiteSpace(ratio)
            ? "1280:720"
            : ratio.Trim() switch
            {
                "16:9" or "1280:720" => "1280:720",
                "9:16" or "720:1280" => "720:1280",
                var other => throw new ArgumentException(
                    $"Runway video does not support the aspect ratio '{other}'. Supported ratios: 16:9, 9:16.", nameof(ratio))
            };

    private static string Bounded(string payload)
        => string.IsNullOrWhiteSpace(payload) ? "provider returned no details" : payload[..Math.Min(payload.Length, 500)];

    private sealed record RunwayTaskResponse(
        [property: JsonPropertyName("id")] string? Id);

    private sealed record RunwayTaskStatus(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("output")] IReadOnlyList<string>? Output,
        [property: JsonPropertyName("failure")] string? Failure = null);

    private sealed record RunwayTaskReading(
        GenerationJobState State,
        Uri? Output,
        string? Status,
        string? FailureCode,
        string? FailureMessage);
}
