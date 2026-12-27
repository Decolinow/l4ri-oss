using System.Text.Json;
using Lari.AI.Core.Shared.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Http;

namespace Lari.AI.Providers.HeyGen.Video;

internal sealed record HeyGenCreated(string VideoId, string? ResolutionNote);

internal sealed record HeyGenVideoReading(
    GenerationJobStatus Status,
    string? VideoUrl,
    string? ThumbnailUrl,
    string? SubtitleUrl,
    double? DurationSeconds);

/// <summary>The HTTP calls of a video: <c>POST /v3/videos</c>, <c>GET /v3/videos/{id}</c> and <c>DELETE /v3/videos/{id}</c>.</summary>
internal sealed class HeyGenVideoClient(HeyGenOptions options, HttpClient httpClient)
{
    private readonly HeyGenRequestSender _sender = new(options, httpClient);

    public Task<HeyGenCreated> CreateAsync(
        IReadOnlyDictionary<string, object> body, string? idempotencyKey, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{options.BaseUrl.TrimEnd('/')}/v3/videos"))
                {
                    Content = JsonContent.Create(body)
                };
                request.Headers.TryAddWithoutValidation("x-api-key", options.ApiKey);
                if (!string.IsNullOrWhiteSpace(idempotencyKey))
                {
                    request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                }

                return request;
            },
            async (response, token) =>
            {
                var data = (await ReadJsonAsync<CreateResponse>(response.Content, token).ConfigureAwait(false))?.Data;
                return string.IsNullOrWhiteSpace(data?.VideoId)
                    ? throw new InvalidDataException("HeyGen did not return a video id.")
                    : new HeyGenCreated(data.VideoId, data.ResolutionNote);
            },
            // A create is safe to repeat after a timeout only when the same idempotency key replays it.
            safeToRepeat: !string.IsNullOrWhiteSpace(idempotencyKey),
            cancellationToken);

    public Task<HeyGenVideoReading> GetAsync(string videoId, string? resolutionNote, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Get, new Uri($"{options.BaseUrl.TrimEnd('/')}/v3/videos/{Uri.EscapeDataString(videoId)}"));
                request.Headers.TryAddWithoutValidation("x-api-key", options.ApiKey);
                return request;
            },
            async (response, token) =>
            {
                var data = (await ReadJsonAsync<GetResponse>(response.Content, token).ConfigureAwait(false))?.Data
                    ?? throw new InvalidDataException("HeyGen returned an invalid video status.");
                GenerationJobStatus status;
                if (string.Equals(data.Status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    status = new GenerationJobStatus(GenerationJobState.Completed, Note: resolutionNote);
                }
                else if (string.Equals(data.Status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    status = new GenerationJobStatus(
                        GenerationJobState.Failed,
                        HeyGenErrorMapper.Bounded(data.FailureCode) ?? "failed",
                        HeyGenErrorMapper.Redact(HeyGenErrorMapper.Bounded(data.FailureMessage) ?? string.Empty, options.ApiKey),
                        resolutionNote);
                }
                else
                {
                    // Any status that is not recognised is still in progress, never an error.
                    status = new GenerationJobStatus(GenerationJobState.InProgress, Note: resolutionNote);
                }

                return new HeyGenVideoReading(status, data.VideoUrl, data.ThumbnailUrl, data.SubtitleUrl, data.Duration);
            },
            safeToRepeat: true,
            cancellationToken);

    public Task<bool> DeleteAsync(string videoId, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(
                    HttpMethod.Delete, new Uri($"{options.BaseUrl.TrimEnd('/')}/v3/videos/{Uri.EscapeDataString(videoId)}"));
                request.Headers.TryAddWithoutValidation("x-api-key", options.ApiKey);
                return request;
            },
            (_, _) => Task.FromResult(true),
            safeToRepeat: true,
            cancellationToken);

    private sealed record CreateResponse([property: JsonPropertyName("data")] CreateData? Data);

    private sealed record CreateData(
        [property: JsonPropertyName("video_id")] string? VideoId,
        [property: JsonPropertyName("resolution_note")] string? ResolutionNote);

    private sealed record GetResponse([property: JsonPropertyName("data")] GetData? Data);

    private sealed record GetData(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("video_url")] string? VideoUrl,
        [property: JsonPropertyName("thumbnail_url")] string? ThumbnailUrl,
        [property: JsonPropertyName("subtitle_url")] string? SubtitleUrl,
        [property: JsonPropertyName("duration")] double? Duration,
        [property: JsonPropertyName("failure_code")] string? FailureCode,
        [property: JsonPropertyName("failure_message")] string? FailureMessage);

    // The answers of these calls are small JSON documents: a larger body is not one of them.
    private static async Task<T?> ReadJsonAsync<T>(HttpContent content, CancellationToken cancellationToken)
    {
        var bytes = await BoundedBodyReader.TryReadAsync(content, 1024 * 1024, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("HeyGen returned an answer larger than 1 MiB.");
        return JsonSerializer.Deserialize<T>(bytes, JsonSerializerOptions.Web);
    }
}
