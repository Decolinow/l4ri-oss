using Lari.AI.Core.Shared.Http;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Http;
using Lari.AI.Providers.Fal.Media;

namespace Lari.AI.Providers.Fal.Queue;

internal sealed record FalSubmission(string RequestId, Uri StatusUrl, Uri ResponseUrl, Uri CancelUrl);

internal sealed record FalVideoOutput(Uri Url, string? ContentType);

/// <summary>The four HTTP calls of the fal queue: submit, status, result and cancel.</summary>
internal sealed class FalQueueClient(FalOptions options, HttpClient httpClient)
{
    private readonly FalRequestSender _sender = new(options, httpClient);

    public Task<FalSubmission> SubmitAsync(object payload, CancellationToken cancellationToken)
        => _sender.SendAsync(
            () =>
            {
                var request = Authorized(HttpMethod.Post, new Uri(
                    $"{options.BaseUrl.TrimEnd('/')}/{options.ModelId.Trim('/')}"));
                request.Headers.TryAddWithoutValidation(
                    "X-Fal-Request-Timeout", options.StartTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
                request.Content = JsonContent.Create(payload);
                return request;
            },
            async (response, token) =>
            {
                var body = await ReadJsonAsync<SubmitResponse>(response.Content, token).ConfigureAwait(false);
                if (body is null || string.IsNullOrWhiteSpace(body.RequestId))
                {
                    throw new InvalidDataException("fal did not return a request id.");
                }

                return new FalSubmission(
                    body.RequestId,
                    QueueUrl(body.StatusUrl, "status_url"),
                    QueueUrl(body.ResponseUrl, "response_url"),
                    QueueUrl(body.CancelUrl, "cancel_url"));
            },
            cancellationToken);

    public Task<GenerationJobStatus> GetStatusAsync(string statusUrl, CancellationToken cancellationToken)
    {
        var url = QueueUrl(statusUrl, "statusUrl");
        return _sender.SendAsync(
            () => Authorized(HttpMethod.Get, url),
            async (response, token) =>
            {
                var body = await ReadJsonAsync<StatusResponse>(response.Content, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("fal returned an invalid status.");
                if (string.Equals(body.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(body.Error))
                    {
                        return new GenerationJobStatus(
                            GenerationJobState.Failed,
                            string.IsNullOrWhiteSpace(body.ErrorType) ? "error" : FalErrorMapper.Bounded(body.ErrorType),
                            FalErrorMapper.Redact(FalErrorMapper.Bounded(body.Error), options.ApiKey));
                    }

                    return new GenerationJobStatus(GenerationJobState.Completed);
                }

                return new GenerationJobStatus(GenerationJobState.InProgress, Note: body.Status);
            },
            cancellationToken);
    }

    public Task<FalVideoOutput> GetResultAsync(string responseUrl, CancellationToken cancellationToken)
    {
        var url = QueueUrl(responseUrl, "responseUrl");
        return _sender.SendAsync(
            () => Authorized(HttpMethod.Get, url),
            async (response, token) =>
            {
                var body = await ReadJsonAsync<ResultResponse>(response.Content, token).ConfigureAwait(false);
                if (body?.Video is null
                    || !Uri.TryCreate(body.Video.Url, UriKind.Absolute, out var videoUrl))
                {
                    throw new InvalidDataException("fal returned a result without a video URL.");
                }

                return new FalVideoOutput(videoUrl, body.Video.ContentType);
            },
            cancellationToken);
    }

    public Task<FalCancelOutcome> CancelAsync(string cancelUrl, CancellationToken cancellationToken)
    {
        var url = QueueUrl(cancelUrl, "cancelUrl");
        return _sender.SendAsync(
            () => Authorized(HttpMethod.Put, url),
            (response, _) => Task.FromResult(response.StatusCode switch
            {
                HttpStatusCode.OK => FalCancelOutcome.Cancelled,
                HttpStatusCode.Accepted => FalCancelOutcome.CancellationRequested,
                HttpStatusCode.BadRequest => FalCancelOutcome.AlreadyCompleted,
                _ => FalCancelOutcome.NotFound
            }),
            cancellationToken,
            status => status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    private HttpRequestMessage Authorized(HttpMethod method, Uri uri)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Authorization", "Key " + options.ApiKey);
        return request;
    }

    // A URL that carries the key must point at the queue host. It is never rebuilt from the model id.
    private Uri QueueUrl(string? value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, new Uri(options.BaseUrl).Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The fal {name} must be an https URL on the queue host.");
        }

        return uri;
    }

    private sealed record SubmitResponse(
        [property: JsonPropertyName("request_id")] string? RequestId,
        [property: JsonPropertyName("status_url")] string? StatusUrl,
        [property: JsonPropertyName("response_url")] string? ResponseUrl,
        [property: JsonPropertyName("cancel_url")] string? CancelUrl);

    private sealed record StatusResponse(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_type")] string? ErrorType);

    private sealed record ResultResponse(
        [property: JsonPropertyName("video")] ResultVideo? Video);

    private sealed record ResultVideo(
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("content_type")] string? ContentType);

    // The answers of these calls are small JSON documents: a larger body is not one of them.
    private static async Task<T?> ReadJsonAsync<T>(HttpContent content, CancellationToken cancellationToken)
    {
        var bytes = await BoundedBodyReader.TryReadAsync(content, 1024 * 1024, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("fal returned an answer larger than 1 MiB.");
        return JsonSerializer.Deserialize<T>(bytes, JsonSerializerOptions.Web);
    }
}
