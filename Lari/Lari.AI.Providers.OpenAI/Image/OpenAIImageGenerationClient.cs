using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.OpenAI.Configuration;

namespace Lari.AI.Providers.OpenAI.Image;

/// <summary>
/// Image generation and editing over the OpenAI-compatible <c>images/generations</c> (JSON) and <c>images/edits</c> (multipart) endpoints, always asking for <c>b64_json</c>.
/// Each call is sent once, without retry, under the <see cref="OpenAIOptions.TimeoutSeconds"/> deadline; a non-success answer throws <see cref="HttpRequestException"/> with a bounded message.
/// The image model is always <see cref="OpenAIOptions.ImageModel"/>.
/// </summary>
/// <param name="options">Endpoint, key, model and timeout.</param>
/// <param name="httpClient">HTTP client used for the calls (it should not follow redirects).</param>
public sealed class OpenAIImageGenerationClient(OpenAIOptions options, HttpClient httpClient) : IImageGenerationClient, IImageEditingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc/>
    /// <remarks>
    /// Without references it posts JSON to <c>images/generations</c>; with references (all must be materialized, at most 16 are sent) it posts a multipart request to <c>images/edits</c>.
    /// The count is clamped to 1 to 4 and the aspect ratio maps to <c>1536x1024</c> (16:9), <c>1024x1536</c> (9:16) or <c>1024x1024</c> (anything else, where no size is sent so the model picks one). The size is sent on the references path as well.
    /// An empty or image-less response throws <see cref="InvalidDataException"/>.
    /// </remarks>
    public async Task<ImageGenerationResult> GenerateAsync(
        ImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        var requestId = Guid.NewGuid().ToString("N");
        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            BuildUri(request.References.Count > 0 ? "images/edits" : "images/generations"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        message.Headers.TryAddWithoutValidation("X-Client-Request-Id", requestId);

        if (request.References.Count > 0)
        {
            if (request.References.Any(reference => !reference.IsMaterialized))
            {
                throw new ArgumentException(
                    "All OpenAI image references must be materialized before invocation.",
                    nameof(request));
            }

            var content = new MultipartFormDataContent();
            AddCommonFormFields(content, request.Prompt, request.Count, request.Quality, request.OutputFormat);
            if (MapSize(request.AspectRatio) is { } size and not "auto")
            {
                content.Add(new StringContent(size), "size");
            }

            foreach (var reference in request.References.Take(16))
            {
                var image = new ByteArrayContent(reference.Content!);
                image.Headers.ContentType = new MediaTypeHeaderValue(
                    string.IsNullOrWhiteSpace(reference.ContentType) ? "image/png" : reference.ContentType);
                content.Add(image, "image[]", FileNameFor(reference.ContentType));
            }

            message.Content = content;
        }
        else
        {
            message.Content = JsonContent.Create(new
            {
                model = options.ImageModel,
                prompt = request.Prompt,
                n = Math.Clamp(request.Count, 1, 4),
                size = MapSize(request.AspectRatio),
                quality = request.Quality,
                output_format = request.OutputFormat,
                response_format = "b64_json"
            });
        }

        var (statusCode, payload, providerRequestId) = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        if ((int)statusCode is < 200 or > 299)
        {
            throw new HttpRequestException(BuildErrorMessage(statusCode, payload));
        }

        var result = JsonSerializer.Deserialize<OpenAIImageResponse>(payload, JsonOptions)
            ?? throw new InvalidDataException("OpenAI returned an empty image response.");
        if (result.Data is null || result.Data.Count == 0)
        {
            throw new InvalidDataException("OpenAI returned no generated images.");
        }

        return ParseResult(result, providerRequestId ?? requestId);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Posts the image, prompt, quality and output format to <c>images/edits</c>. A <see cref="ImageEditRequest.Mask"/> is the base64 text of a PNG
    /// (the same form the Google adapter reads) and is sent as the <c>mask</c> file part. The count is clamped to 1 to 4.
    /// Throws <see cref="ArgumentException"/> for a blank prompt, an empty image or a mask that is not valid base64.
    /// </remarks>
    public async Task<ImageGenerationResult> EditAsync(
        ImageEditRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Image is not { Length: > 0 })
        {
            throw new ArgumentException("Image edit input cannot be empty.", nameof(request));
        }

        byte[]? mask = null;
        if (!string.IsNullOrWhiteSpace(request.Mask))
        {
            try
            {
                mask = Convert.FromBase64String(request.Mask);
            }
            catch (FormatException exception)
            {
                throw new ArgumentException("The image edit mask must be the base64 text of a PNG.", nameof(request), exception);
            }
        }

        var requestId = Guid.NewGuid().ToString("N");
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildUri("images/edits"));
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        message.Headers.TryAddWithoutValidation("X-Client-Request-Id", requestId);
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(options.ImageModel), "model");
        content.Add(new StringContent(request.Prompt), "prompt");
        content.Add(new StringContent(Math.Clamp(request.Count, 1, 4).ToString(System.Globalization.CultureInfo.InvariantCulture)), "n");
        AddOptionalFormField(content, "quality", request.Quality);
        AddOptionalFormField(content, "output_format", request.OutputFormat);
        content.Add(new StringContent("b64_json"), "response_format");
        var image = new ByteArrayContent(request.Image);
        image.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(request.ContentType) ? "image/png" : request.ContentType);
        content.Add(image, "image", FileNameFor(request.ContentType));
        if (mask is { Length: > 0 })
        {
            var maskPart = new ByteArrayContent(mask);
            maskPart.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            content.Add(maskPart, "mask", "mask.png");
        }

        message.Content = content;

        var (statusCode, payload, providerRequestId) = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        if ((int)statusCode is < 200 or > 299)
        {
            throw new HttpRequestException(BuildErrorMessage(statusCode, payload));
        }

        var parsed = JsonSerializer.Deserialize<OpenAIImageResponse>(payload, JsonOptions)
            ?? throw new InvalidDataException("OpenAI returned an empty image edit response.");
        if (parsed.Data is null || parsed.Data.Count == 0)
        {
            throw new InvalidDataException("OpenAI returned no edited images.");
        }
        return ParseResult(parsed, providerRequestId ?? requestId);
    }

    /// <summary>
    /// Sends one request under the <see cref="OpenAIOptions.TimeoutSeconds"/> deadline of this client (the named
    /// <see cref="HttpClient"/> has none), reading the body inside the same deadline. A deadline that expires is a
    /// <see cref="TimeoutException"/>; a cancellation by the caller stays an <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<(HttpStatusCode StatusCode, string Payload, string? RequestId)> SendAsync(
        HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var seconds = Math.Max(1, options.TimeoutSeconds);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds) ? requestIds.FirstOrDefault() : null;
            return (response.StatusCode, payload, requestId);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"OpenAI image generation did not finish within {seconds} seconds; it may still have been processed and billed.",
                exception);
        }
    }

    private ImageGenerationResult ParseResult(OpenAIImageResponse result, string requestId)
    {
        var usage = MapUsage(result.Usage);
        var images = result.Data!.Select(item =>
        {
            if (string.IsNullOrWhiteSpace(item.B64Json))
            {
                throw new InvalidDataException("OpenAI image response did not contain b64_json content.");
            }

            return new GeneratedImage(
                Convert.FromBase64String(item.B64Json),
                ContentType(item.OutputFormat),
                item.RevisedPrompt,
                requestId,
                "provider-checked",
                null,
                usage).WithDimensionsFromContent();
        }).ToArray();

        return new ImageGenerationResult(images, "openai", options.ImageModel);
    }

    private static GenerationUsage? MapUsage(OpenAIImageUsage? usage)
        => usage is null || (usage.InputTokens is null && usage.OutputTokens is null && usage.TotalTokens is null)
            ? null
            : new GenerationUsage(usage.InputTokens, usage.OutputTokens, usage.TotalTokens);

    private static string FileNameFor(string? contentType)
        => contentType?.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => "input.jpg",
            "image/webp" => "input.webp",
            _ => "input.png"
        };

    private void AddCommonFormFields(
        MultipartFormDataContent content,
        string prompt,
        int count,
        string? quality,
        string? outputFormat)
    {
        content.Add(new StringContent(options.ImageModel), "model");
        content.Add(new StringContent(prompt), "prompt");
        content.Add(new StringContent(Math.Clamp(count, 1, 4).ToString(System.Globalization.CultureInfo.InvariantCulture)), "n");
        AddOptionalFormField(content, "quality", quality);
        AddOptionalFormField(content, "output_format", outputFormat);
        content.Add(new StringContent("b64_json"), "response_format");
    }

    private static void AddOptionalFormField(MultipartFormDataContent content, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            content.Add(new StringContent(value), name);
        }
    }

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    private static string MapSize(string? aspectRatio)
        => aspectRatio?.Trim() switch
        {
            "16:9" => "1536x1024",
            "9:16" => "1024x1536",
            "1:1" => "1024x1024",
            _ => "auto"
        };

    private static string ContentType(string? outputFormat)
        => outputFormat?.Trim().ToLowerInvariant() switch
        {
            "jpeg" or "jpg" => "image/jpeg",
            "webp" => "image/webp",
            _ => "image/png"
        };

    private static string BuildErrorMessage(System.Net.HttpStatusCode statusCode, string payload)
    {
        try
        {
            var error = JsonSerializer.Deserialize<OpenAIErrorResponse>(payload, JsonOptions)?.Error;
            if (!string.IsNullOrWhiteSpace(error?.Message))
            {
                return $"OpenAI image generation failed ({(int)statusCode}): {error.Message}";
            }
        }
        catch (JsonException)
        {
            // Fall through to a bounded provider response.
        }

        return $"OpenAI image generation failed ({(int)statusCode}).";
    }

    private sealed record OpenAIImageResponse(
        [property: JsonPropertyName("data")] IReadOnlyList<OpenAIImageItem>? Data,
        [property: JsonPropertyName("usage")] OpenAIImageUsage? Usage = null);

    private sealed record OpenAIImageUsage(
        [property: JsonPropertyName("input_tokens")] long? InputTokens,
        [property: JsonPropertyName("output_tokens")] long? OutputTokens,
        [property: JsonPropertyName("total_tokens")] long? TotalTokens);

    private sealed record OpenAIImageItem(
        [property: JsonPropertyName("b64_json")] string? B64Json,
        [property: JsonPropertyName("revised_prompt")] string? RevisedPrompt,
        [property: JsonPropertyName("output_format")] string? OutputFormat);

    private sealed record OpenAIErrorResponse(
        [property: JsonPropertyName("error")] OpenAIError? Error);

    private sealed record OpenAIError(
        [property: JsonPropertyName("message")] string? Message);
}
