using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Configuration;

namespace Lari.AI.Providers.Google.Media;

/// <summary>
/// Google Veo video generation. It also implements <see cref="IAsyncGenerationClient{TRequest, TResult}"/>: the
/// long-running operation name is the handle id, so any client instance can check and fetch a submitted render.
/// Veo has no idempotency key, so the one passed to <c>SubmitAsync</c> is ignored.
/// </summary>
public sealed class GoogleVeoGenerationClient(
    GoogleMediaOptions options,
    HttpClient httpClient,
    IGoogleAccessTokenProvider accessTokenProvider) :
    IVideoGenerationClient,
    IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
{
    private const string ProviderName = "google-veo";
    private const string DurationKey = "durationSeconds";
    private const int MaxReferences = 3;

    /// <inheritdoc/>
    /// <remarks>
    /// Submits <c>predictLongRunning</c> and polls the operation up to <see cref="GoogleMediaOptions.MaxPollAttempts"/> times, waiting <see cref="GoogleMediaOptions.PollIntervalSeconds"/> (at least 1 s) between polls.
    /// The request is refused with <see cref="ArgumentException"/> unless the duration is 4, 6 or 8 seconds (8 with references), at most three materialized references are given and the aspect ratio is 16:9 or 9:16.
    /// A failed operation and a non-success HTTP answer throw <see cref="LariException"/> (provider error, or the category of the status as for Imagen); running out of polls throws <see cref="LariException"/> with category <see cref="LariErrorCategory.ModelUnavailable"/> (the operation may still finish on the provider side). A result given as a <c>gs://</c> URI is downloaded from Cloud Storage.
    /// </remarks>
    public async Task<VideoGenerationResult> GenerateAsync(
        VideoGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        var submitted = await SubmitOperationAsync(request, cancellationToken).ConfigureAwait(false);
        var completedPayload = await PollOperationAsync(submitted.OperationName, cancellationToken).ConfigureAwait(false);
        return await MapResultAsync(
            completedPayload,
            request.DurationSeconds,
            submitted.RequestId,
            submitted.OperationName,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Submits the operation and returns its name as the handle id; <paramref name="idempotencyKey"/> is ignored. The same request validation as <see cref="GenerateAsync"/> applies.</remarks>
    public async Task<GenerationJobHandle> SubmitAsync(
        VideoGenerationRequest request,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var submitted = await SubmitOperationAsync(request, cancellationToken).ConfigureAwait(false);
        return new GenerationJobHandle(
            submitted.OperationName,
            ProviderName,
            options.VideoModel,
            new Dictionary<string, string>
            {
                [DurationKey] = request.DurationSeconds.ToString(CultureInfo.InvariantCulture)
            });
    }

    /// <inheritdoc/>
    /// <remarks>Reads the operation once. Throws <see cref="ArgumentException"/> when the handle was not issued by this provider.</remarks>
    public async Task<GenerationJobStatus> GetStatusAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        EnsureVeoHandle(handle);
        var operation = await ReadOperationAsync(handle.ProviderRequestId, cancellationToken).ConfigureAwait(false);
        return new GenerationJobStatus(operation.State, operation.FailureCode, operation.FailureMessage);
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="LariException"/> (invalid request) when the operation is not completed, and <see cref="ArgumentException"/> for a handle of another provider. The duration is taken from the handle data (0 when absent).</remarks>
    public async Task<VideoGenerationResult> GetResultAsync(
        GenerationJobHandle handle,
        CancellationToken cancellationToken = default)
    {
        EnsureVeoHandle(handle);
        var operation = await ReadOperationAsync(handle.ProviderRequestId, cancellationToken).ConfigureAwait(false);
        if (operation.State != GenerationJobState.Completed)
        {
            throw GoogleMediaErrors.Operation(
                LariErrorCategory.InvalidRequest,
                $"Google Veo operation is not completed (state {operation.State}); the result cannot be fetched.");
        }

        var duration = handle.ProviderData is not null
            && handle.ProviderData.TryGetValue(DurationKey, out var stored)
            && int.TryParse(stored, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
        return await MapResultAsync(operation.Payload, duration, handle.ProviderRequestId, handle.ProviderRequestId, cancellationToken)
            .ConfigureAwait(false);
    }

    private static void EnsureVeoHandle(GenerationJobHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!string.Equals(handle.ProviderName, ProviderName, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(handle.ProviderRequestId))
        {
            throw new ArgumentException("The handle does not belong to a Google Veo operation.", nameof(handle));
        }
    }

    /// <summary>
    /// Refuses what Veo cannot honour instead of changing the request: at most three references, a duration of
    /// 4, 6 or 8 seconds (8 with references) and a 16:9 or 9:16 ratio. The limits differ between Veo versions.
    /// </summary>
    private static void ValidateRequest(VideoGenerationRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.References.Any(reference => !reference.IsMaterialized))
        {
            throw new ArgumentException(
                "All Google Veo references must be materialized before invocation.",
                nameof(request));
        }

        if (request.References.Count > MaxReferences)
        {
            throw new ArgumentException(
                $"Google Veo accepts at most {MaxReferences} reference images; {request.References.Count} were supplied.",
                nameof(request));
        }

        if (request.References.Count > 0 && request.DurationSeconds != 8)
        {
            throw new ArgumentException(
                "Google Veo requires a duration of 8 seconds when reference images are used.", nameof(request));
        }

        if (request.DurationSeconds is not (4 or 6 or 8))
        {
            throw new ArgumentException(
                $"Google Veo supports durations of 4, 6 or 8 seconds; {request.DurationSeconds} was requested.",
                nameof(request));
        }

        if (request.Fps is not null)
        {
            throw new ArgumentException("Google Veo does not let the caller choose the frame rate.", nameof(request));
        }

        if (request.Seed is not (null or (>= 0 and <= uint.MaxValue)))
        {
            throw new ArgumentException("The Google Veo seed must fit an unsigned 32-bit integer.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.Resolution) && request.Resolution.Trim().ToLowerInvariant() is not ("720p" or "1080p" or "4k"))
        {
            throw new ArgumentException(
                $"Google Veo does not support the resolution '{request.Resolution}'. Supported resolutions: 720p, 1080p, 4k.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.AspectRatio) && request.AspectRatio.Trim() is not ("16:9" or "9:16"))
        {
            throw new ArgumentException(
                $"Google Veo does not support the aspect ratio '{request.AspectRatio}'. Supported ratios: 16:9, 9:16.",
                nameof(request));
        }
    }

    private async Task<(string OperationName, string RequestId)> SubmitOperationAsync(
        VideoGenerationRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(request);
        if (string.IsNullOrWhiteSpace(options.VideoModel))
        {
            throw GoogleMediaConfigurationException.ModelNotConfigured(
                nameof(GoogleMediaOptions.VideoModel), "video generation");
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, BuildModelUri("predictLongRunning"));
        await AddAuthorizationAsync(message, cancellationToken);
        var instance = new Dictionary<string, object?>
        {
            ["prompt"] = request.Prompt
        };
        if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
        {
            instance["negativePrompt"] = request.NegativePrompt;
        }

        if (request.References.Count > 0)
        {
            instance["referenceImages"] = request.References.Select(reference => new
            {
                image = new
                {
                    bytesBase64Encoded = Convert.ToBase64String(reference.Content!),
                    mimeType = string.IsNullOrWhiteSpace(reference.ContentType) ? "image/png" : reference.ContentType
                },
                referenceType = reference.Role?.Equals("style", StringComparison.OrdinalIgnoreCase) == true
                    ? "style"
                    : "asset"
            }).ToArray();
        }
        var parameters = new Dictionary<string, object?>
        {
            ["aspectRatio"] = MapAspectRatio(request.AspectRatio),
            ["durationSeconds"] = request.DurationSeconds,
            ["sampleCount"] = 1,
            ["generateAudio"] = request.GenerateAudio,
            ["resolution"] = string.IsNullOrWhiteSpace(request.Resolution) ? ResolveResolution() : request.Resolution.Trim().ToLowerInvariant(),
            ["storageUri"] = request.OutputStorageUri ?? options.OutputStorageUri
        };
        if (request.Seed is { } seed)
        {
            parameters["seed"] = seed;
        }

        message.Content = JsonContent.Create(new { instances = new[] { instance }, parameters });

        using var response = await httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var payload = await ReadOperationPayloadAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleMediaErrors.Http("Google Veo failed", response.StatusCode, payload);
        }

        var operationName = ExtractOperationName(payload)
            ?? throw new InvalidDataException("Google Veo did not return a long-running operation name.");
        var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds)
            ? requestIds.FirstOrDefault() ?? operationName
            : operationName;
        return (operationName, requestId);
    }

    // One read of the operation. The payload is returned only for a finished operation.
    private async Task<VeoOperationReading> ReadOperationAsync(string operationName, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildFetchOperationUri(operationName));
        await AddAuthorizationAsync(request, cancellationToken);
        request.Content = JsonContent.Create(new { operationName });
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var payload = await ReadOperationPayloadAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw GoogleMediaErrors.Http($"Google Veo polling failed for operation {operationName}", response.StatusCode, payload);
        }

        using var document = JsonDocument.Parse(payload);
        if (document.RootElement.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
        {
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                return new VeoOperationReading(
                    GenerationJobState.Failed, payload, "operation_error", Bounded(error.ToString()));
            }

            return new VeoOperationReading(GenerationJobState.Completed, payload, null, null);
        }

        return new VeoOperationReading(GenerationJobState.InProgress, payload, null, null);
    }

    private async Task<string> PollOperationAsync(string operationName, CancellationToken cancellationToken)
    {
        var transientFailures = 0;
        for (var attempt = 0; attempt < Math.Max(1, options.MaxPollAttempts); attempt++)
        {
            VeoOperationReading operation;
            try
            {
                operation = await ReadOperationAsync(operationName, cancellationToken).ConfigureAwait(false);
                transientFailures = 0;
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken) && ++transientFailures <= MaxTransientPollFailures)
            {
                // A 429, a 5xx or a dropped connection on one status check must not abort a paid render: ask again after the interval.
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception exception) when (IsTransient(exception, cancellationToken))
            {
                throw GoogleMediaErrors.Operation(
                    LariErrorCategory.ModelUnavailable,
                    $"Google Veo status checks kept failing; the render may still finish. Operation: {operationName}. Last error: {exception.Message}");
            }

            if (operation.State == GenerationJobState.Failed)
            {
                throw GoogleMediaErrors.Operation(LariErrorCategory.ProviderError, $"Google Veo operation failed: {operation.FailureMessage}");
            }

            if (operation.State == GenerationJobState.Completed)
            {
                return operation.Payload;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollIntervalSeconds)), cancellationToken).ConfigureAwait(false);
        }

        throw GoogleMediaErrors.Operation(
            LariErrorCategory.ModelUnavailable,
            $"Google Veo operation did not complete before the polling deadline. Operation: {operationName}.");
    }

    private const int MaxTransientPollFailures = 3;

    private async Task<VideoGenerationResult> MapResultAsync(
        string completedPayload,
        int durationSeconds,
        string requestId,
        string operationName,
        CancellationToken cancellationToken)
    {
        var safetyResult = ExtractScalar(completedPayload, "raiMediaFilteredCount") is "0" or null
            ? "provider-checked"
            : "provider-filtered";
        var inlineVideo = GoogleImagenGenerationClient.ExtractBase64Values(completedPayload, "bytesBase64Encoded")
            .FirstOrDefault();
        var sourceUri = ExtractScalar(completedPayload, "gcsUri");
        byte[]? videoBytes = null;
        if (!string.IsNullOrWhiteSpace(inlineVideo))
        {
            // The base64 text is checked before it is decoded: four characters carry three bytes.
            if ((long)inlineVideo.Length / 4 * 3 > options.MaxDownloadBytes)
            {
                throw MaxDownloadExceeded();
            }

            videoBytes = Convert.FromBase64String(inlineVideo);
        }
        else if (!string.IsNullOrWhiteSpace(sourceUri))
        {
            videoBytes = await DownloadGcsObjectAsync(sourceUri, operationName, cancellationToken).ConfigureAwait(false);
        }

        if (videoBytes is not { Length: > 0 })
        {
            if (GoogleMediaErrors.WasFiltered(ExtractScalar(completedPayload, "raiMediaFilteredCount")))
            {
                throw GoogleMediaErrors.ContentFiltered(
                    "Google Veo",
                    ExtractScalar(completedPayload, "raiMediaFilteredCount"),
                    ExtractScalar(completedPayload, "raiMediaFilteredReasons"));
            }

            throw new InvalidDataException("Google Veo returned neither inline video bytes nor a downloadable storage URI.");
        }

        if (!HasMp4Signature(videoBytes))
        {
            throw new InvalidDataException("Google Veo returned a video that is not an MP4 file.");
        }

        return new VideoGenerationResult(
            new GeneratedVideo(
                videoBytes,
                "video/mp4",
                durationSeconds,
                requestId,
                safetyResult,
                null,
                sourceUri),
            ProviderName,
            options.VideoModel);
    }

    private sealed record VeoOperationReading(
        GenerationJobState State,
        string Payload,
        string? FailureCode,
        string? FailureMessage);

    private async Task AddAuthorizationAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        => message.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", await accessTokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false));

    private Uri BuildModelUri(string action)
        => new($"{options.BaseUrl.TrimEnd('/')}/v1/projects/{Uri.EscapeDataString(options.ProjectId)}/locations/{Uri.EscapeDataString(options.Location)}/publishers/google/models/{Uri.EscapeDataString(options.VideoModel)}:{action}");

    // A publisher model operation is read with fetchPredictOperation on the model that started it; its name carries that model.
    private Uri BuildFetchOperationUri(string operationName)
    {
        var name = operationName.Trim('/');
        var end = name.IndexOf("/operations/", StringComparison.Ordinal);
        return end > 0 && name.Contains("/models/", StringComparison.Ordinal)
            ? new($"{options.BaseUrl.TrimEnd('/')}/v1/{name[..end]}:fetchPredictOperation")
            : BuildModelUri("fetchPredictOperation");
    }

    private async Task<byte[]> DownloadGcsObjectAsync(string storageUri, string operationName, CancellationToken cancellationToken)
    {
        if (!storageUri.StartsWith("gs://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Google Veo returned an unsupported storage URI.");
        }

        var path = storageUri[5..];
        var separator = path.IndexOf('/');
        if (separator <= 0 || separator == path.Length - 1)
        {
            throw new InvalidDataException("Google Veo returned an invalid Cloud Storage URI.");
        }

        var bucket = path[..separator];
        var objectName = path[(separator + 1)..];
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(objectName)}?alt=media");
        await AddAuthorizationAsync(request, cancellationToken);
        using var response = await httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw GoogleMediaErrors.Http($"Google Cloud Storage download failed for operation {operationName}", response.StatusCode, payload);
        }

        if (response.Content.Headers.ContentLength is { } declaredLength && declaredLength > options.MaxDownloadBytes)
        {
            throw MaxDownloadExceeded();
        }

        var bytes = await ReadBoundedAsync(response.Content, cancellationToken).ConfigureAwait(false);
        return bytes.Length > 0
            ? bytes
            : throw new InvalidDataException("Google Cloud Storage returned an empty video object.");
    }

    private async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // Undeclared lengths (chunked transfer) are enforced on the streamed byte count.
        var limit = options.MaxDownloadBytes;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > limit)
            {
                throw MaxDownloadExceeded();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // The operation answer carries an inline video as base64 (4 characters for 3 bytes) next to a little JSON.
    private async Task<string> ReadOperationPayloadAsync(HttpContent content, CancellationToken cancellationToken)
        => await GoogleMediaErrors.ReadPayloadAsync(
            content, checked(options.MaxDownloadBytes / 3 * 4 + 65_536), "Google Veo operation", cancellationToken).ConfigureAwait(false);

    private static bool HasMp4Signature(byte[] bytes)
        => bytes.Length >= 12 && bytes[4] == (byte)'f' && bytes[5] == (byte)'t' && bytes[6] == (byte)'y' && bytes[7] == (byte)'p';

    private static bool IsTransient(Exception exception, CancellationToken cancellationToken)
        => exception switch
        {
            LariException lari => lari.Category is LariErrorCategory.RateLimited or LariErrorCategory.ModelUnavailable,
            HttpRequestException => true,
            _ => false
        } && !cancellationToken.IsCancellationRequested;

    private InvalidDataException MaxDownloadExceeded()
        => new($"Google Veo output exceeds the maximum download size of {options.MaxDownloadBytes} bytes.");

    private string ResolveResolution()
        => string.IsNullOrWhiteSpace(options.VideoResolution)
            ? GoogleMediaOptions.DefaultVideoResolution
            : options.VideoResolution.Trim();

    private static string MapAspectRatio(string? ratio)
        => string.IsNullOrWhiteSpace(ratio) ? "16:9" : ratio.Trim();

    private static string? ExtractOperationName(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
    }

    private static string? ExtractScalar(string payload, string propertyName)
    {
        using var document = JsonDocument.Parse(payload);
        return FindScalar(document.RootElement, propertyName);
    }

    private static string? FindScalar(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.NameEquals(propertyName))
                {
                    return property.Value.ToString();
                }

                var nested = FindScalar(property.Value, propertyName);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindScalar(item, propertyName);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static string Bounded(string payload) => GoogleMediaErrors.Bounded(payload);
}
