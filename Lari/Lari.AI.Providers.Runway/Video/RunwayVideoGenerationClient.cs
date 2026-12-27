using System.Text;
using Lari.AI.Core.Shared.Http;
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
    IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>,
    ICancelableGenerationClient
{
    private const string ProviderName = "runway";
    private const string DurationKey = "durationSeconds";

    /// <summary>
    /// Creates a text-to-video task (<c>POST v1/text_to_video</c>), polls it and downloads the output, all inside one
    /// <see cref="RunwayOptions.TimeoutSeconds"/> deadline. A request with reference images is refused with
    /// <see cref="NotSupportedException"/>; a failed task throws <see cref="InvalidOperationException"/>. Running out of polls or of the
    /// deadline (without the caller cancelling) throws <see cref="RunwayTimeoutException"/>, which carries the handle of the task so it can be fetched later.
    /// A status check that fails with a 429, a 5xx or a dropped connection is asked again a few times before the call gives up.
    /// </summary>
    /// <param name="request">The prompt, the aspect ratio (16:9 or 9:16, landscape when empty; any other value throws <see cref="ArgumentException"/>) and the duration, which is clamped to 2 to 10 seconds.</param>
    /// <param name="cancellationToken">Cancels the call; a task that was already created is then cancelled at Runway as a best effort.</param>
    /// <returns>The downloaded video; its duration is the clamped value that was sent.</returns>
    public async Task<VideoGenerationResult> GenerateAsync(
        VideoGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildTextRequest(request);
        return await CompleteTaskAsync(create, ClampDuration(request.DurationSeconds), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates an image-to-video task (<c>POST v1/image_to_video</c>) with the image inlined as a base64 data URI, polls it and
    /// downloads the output; creation and polling share one <see cref="RunwayOptions.TimeoutSeconds"/> deadline and the download has <see cref="RunwayOptions.DownloadTimeoutSeconds"/>.
    /// </summary>
    /// <param name="request">The prompt, the image bytes (a missing content type is sent as <c>image/png</c>), the aspect ratio and the duration, with the same rules as <see cref="GenerateAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The downloaded video; its duration is the clamped value that was sent.</returns>
    public async Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        using var create = BuildImageRequest(request);
        return await CompleteTaskAsync(create, ClampDuration(request.DurationSeconds), cancellationToken).ConfigureAwait(false);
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
        return await DownloadWithOwnDeadlineAsync(task.Output, handle.ProviderRequestId, duration, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Calls <c>DELETE v1/tasks/{id}</c>, which cancels a running or pending task. A 404 means the task is already gone and is not an
    /// error; any other failure status throws <see cref="HttpRequestException"/>.
    /// </remarks>
    public async Task CancelAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
    {
        EnsureRunwayHandle(handle);
        using var timeout = CreateTimeout(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Delete, BuildUri($"v1/tasks/{Uri.EscapeDataString(handle.ProviderRequestId)}"));
        AddHeaders(request);
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            var payload = await ReadAnswerAsync(response.Content, timeout.Token).ConfigureAwait(false);
            throw new HttpRequestException(
                $"Runway task cancellation failed ({(int)response.StatusCode}): {Bounded(payload)}", null, response.StatusCode);
        }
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

    // The tenant timeout bounds one call (create and polling; the download has its own deadline); the HttpClient itself has no timeout.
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
        using var timeout = CreateTimeout(cancellationToken);
        string? taskId = null;
        try
        {
            taskId = await CreateTaskAsync(create, timeout.Token).ConfigureAwait(false);
            var outputUri = await PollTaskAsync(taskId, durationSeconds, timeout.Token).ConfigureAwait(false);
            return await DownloadWithOwnDeadlineAsync(outputUri, taskId, durationSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && taskId is not null)
        {
            // Nobody is waiting for this task any more: stop it at Runway before leaving.
            await GenerationJobCancellation.TryCancelAsync(this, HandleFor(taskId, durationSeconds)).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The deadline of the call, not a cancel by the caller: the task is paid for and may still finish.
            throw new RunwayTimeoutException(
                taskId is null
                    ? "The Runway call ran out of time before the task was created; the outcome is unknown."
                    : $"The Runway call ran out of time; task {taskId} may still finish and can be fetched with its handle.",
                taskId is null ? null : HandleFor(taskId, durationSeconds),
                exception);
        }
    }

    // The download has a deadline of its own: a render that took most of the call timeout still gets its time to be fetched, and one that
    // runs out says so with the handle (the task finished and is paid for, so the video can be fetched again).
    private async Task<VideoGenerationResult> DownloadWithOwnDeadlineAsync(
        Uri outputUri,
        string taskId,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        downloadTimeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.DownloadTimeoutSeconds)));
        try
        {
            return await DownloadAsync(outputUri, taskId, durationSeconds, downloadTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RunwayTimeoutException(
                $"The download of the video of Runway task {taskId} ran out of time; the task finished and the video can be fetched with its handle.",
                HandleFor(taskId, durationSeconds),
                exception);
        }
    }

    private GenerationJobHandle HandleFor(string taskId, int durationSeconds)
        => new(
            taskId,
            ProviderName,
            options.Model,
            new Dictionary<string, string> { [DurationKey] = durationSeconds.ToString(CultureInfo.InvariantCulture) });

    private async Task<string> CreateTaskAsync(HttpRequestMessage create, CancellationToken cancellationToken)
    {
        using var createResponse = await httpClient.SendAsync(
            create, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        // The answer has started to arrive, so the task may already exist and be billed: its id is read even when the deadline of the
        // call has just expired, with a short limit of its own.
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var createPayload = await ReadAnswerAsync(createResponse.Content, grace.Token).ConfigureAwait(false);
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
        var payload = await ReadAnswerAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Runway task polling failed ({(int)response.StatusCode}): {Bounded(payload)}", null, response.StatusCode);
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

    private async Task<Uri> PollTaskAsync(string taskId, int durationSeconds, CancellationToken cancellationToken)
    {
        var transientFailures = 0;
        for (var attempt = 0; attempt < Math.Max(1, options.MaxPollAttempts); attempt++)
        {
            RunwayTaskReading task;
            try
            {
                task = await ReadTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
                transientFailures = 0;
            }
            catch (HttpRequestException exception) when (IsTransient(exception) && ++transientFailures <= MaxTransientPollFailures)
            {
                // One 429, 5xx or dropped connection among many checks must not abort a paid render: ask again after the interval.
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException exception) when (IsTransient(exception))
            {
                throw new RunwayTimeoutException(
                    $"Runway status checks kept failing; task {taskId} may still finish and can be fetched with its handle. Last error: {exception.Message}",
                    HandleFor(taskId, durationSeconds),
                    exception);
            }

            if (task.State == GenerationJobState.Completed)
            {
                return task.Output!;
            }

            if (task.State == GenerationJobState.Failed)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(task.FailureMessage)
                        ? $"Runway task ended with status {task.Status}."
                        : $"Runway task ended with status {task.Status}: {task.FailureMessage}");
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
        }

        throw new RunwayTimeoutException(
            $"Runway task {taskId} did not complete before the polling deadline; it can still be fetched with its handle.",
            HandleFor(taskId, durationSeconds));
    }

    // Task answers are small JSON documents: a larger body is not one of them.
    private static async Task<string> ReadAnswerAsync(HttpContent content, CancellationToken cancellationToken)
        => Encoding.UTF8.GetString(await BoundedBodyReader.TryReadAsync(content, 1024 * 1024, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Runway returned an answer larger than 1 MiB."));

    private const int MaxTransientPollFailures = 3;

    private static bool IsTransient(HttpRequestException exception)
        => exception.StatusCode is null or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError;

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

        // The length of the file wins; the length that was asked for is the fallback and the result then says it is an estimate.
        var fromFile = Mp4Duration.TryReadSeconds(media.Content);
        return new VideoGenerationResult(
            new GeneratedVideo(media.Content, media.ContentType, fromFile ?? durationSeconds, taskId)
            {
                DurationIsEstimated = fromFile is null
            },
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

    private string Bounded(string payload)
    {
        // Redacted before the cut, so a key that straddles the limit does not survive as a fragment.
        var redacted = OutboundHttp.Redact(payload, options.ApiKey);
        return string.IsNullOrWhiteSpace(redacted) ? "provider returned no details" : redacted[..Math.Min(redacted.Length, 500)];
    }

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
