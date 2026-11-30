using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Transport;

namespace Lari.AI.Providers.Pollinations.Media;

/// <summary>
/// Image generation and editing over the Pollinations OpenAI-compatible endpoints <c>POST v1/images/generations</c> (JSON) and
/// <c>POST v1/images/edits</c> (multipart). Always asks for <c>b64_json</c>; a URL result is downloaded without the bearer key.
/// Requests are sent once, bounded by <see cref="PollinationsOptions.ImageTimeoutSeconds"/>.
/// </summary>
public sealed class PollinationsImageGenerationClient : IImageGenerationClient, IImageEditingClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly PollinationsOptions options;
    private static readonly Lazy<HttpClient> SharedDownloadClient = new(() => new HttpClient(
        new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }));
    private readonly HttpClient httpClient;
    private readonly HttpClient? downloadClient;

    /// <summary>Creates the client and configures the shared HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint, image model and timeout. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">HTTP client to use. Must not be <see langword="null"/>; it is not disposed by this class.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public PollinationsImageGenerationClient(PollinationsOptions options, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        this.options = options;
        this.httpClient = httpClient;
        PollinationsTransport.ConfigureHttpClient(httpClient, options);
    }

    internal PollinationsImageGenerationClient(PollinationsOptions options, HttpClient httpClient, HttpClient downloadClient)
        : this(options, httpClient)
    {
        this.downloadClient = downloadClient ?? throw new ArgumentNullException(nameof(downloadClient));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Uses <see cref="PollinationsOptions.ImageModel"/> (the request carries no model). The aspect ratio maps to <c>1536x1024</c> (16:9),
    /// <c>1024x1536</c> (9:16) or <c>1024x1024</c> (anything else). With exactly one materialized reference image the call is delegated to
    /// <see cref="EditAsync"/>; more than one reference, or a reference that is not materialized, throws <see cref="ArgumentException"/>.
    /// </remarks>
    public async Task<ImageGenerationResult> GenerateAsync(
        ImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.References.Count > 0)
        {
            if (request.References.Count > 1 || request.References.Any(reference => !reference.IsMaterialized))
            {
                throw new ArgumentException(
                    "Pollinations image conditioning requires one materialized reference image.",
                    nameof(request));
            }

            var reference = request.References[0];
            return await EditAsync(
                new ImageEditRequest(
                    request.Prompt,
                    reference.Content!,
                    reference.ContentType,
                    Count: request.Count,
                    Quality: request.Quality,
                    OutputFormat: request.OutputFormat),
                cancellationToken).ConfigureAwait(false);
        }

        var body = JsonSerializer.Serialize(new
        {
            model = options.ImageModel,
            prompt = request.Prompt,
            size = MapSize(request.AspectRatio),
            quality = request.Quality,
            n = Math.Max(1, request.Count),
            response_format = "b64_json",
            output_format = request.OutputFormat
        }, JsonOptions);
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, options.ImageTimeoutSeconds);

        using var response = await PollinationsTransport.SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Post, BuildUri("v1/images/generations"))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            },
            options,
            timeout.Token).ConfigureAwait(false);

        return await ParseResponseAsync(response, "image generation", timeout.Token).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> when the prompt is blank or the image is empty. Non-success responses throw <see cref="Exceptions.PollinationsException"/>; an empty or unparsable body throws <see cref="InvalidDataException"/>.</remarks>
    public async Task<ImageGenerationResult> EditAsync(
        ImageEditRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Image is not { Length: > 0 })
        {
            throw new ArgumentException("Pollinations image edit input cannot be empty.", nameof(request));
        }

        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, options.ImageTimeoutSeconds);
        using var response = await PollinationsTransport.SendWithRetryAsync(
            httpClient,
            () =>
            {
                var content = new MultipartFormDataContent();
                content.Add(new StringContent(options.ImageModel), "model");
                content.Add(new StringContent(request.Prompt), "prompt");
                content.Add(new StringContent("b64_json"), "response_format");
                content.Add(new StringContent(Math.Max(1, request.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)), "n");
                AddOptional(content, "quality", request.Quality);
                AddOptional(content, "output_format", request.OutputFormat);
                AddOptional(content, "mask", request.Mask);

                var image = new ByteArrayContent(request.Image);
                image.Headers.ContentType = new MediaTypeHeaderValue(
                    string.IsNullOrWhiteSpace(request.ContentType) ? "image/png" : request.ContentType);
                content.Add(image, "image", FileNameFor(request.ContentType));
                return new HttpRequestMessage(HttpMethod.Post, BuildUri("v1/images/edits"))
                {
                    Content = content
                };
            },
            options,
            timeout.Token).ConfigureAwait(false);

        return await ParseResponseAsync(response, "image edit", timeout.Token).ConfigureAwait(false);
    }

    private async Task<ImageGenerationResult> ParseResponseAsync(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await PollinationsTransport.CreateExceptionAsync(response, operation, cancellationToken).ConfigureAwait(false);
        }

        var contentType = response.Content.Headers.ContentType?.MediaType;
        var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;

        if (contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Result([new GeneratedImage(payload, contentType, ProviderRequestId: requestId).WithDimensionsFromContent()], requestId);
        }

        if (payload.Length == 0)
        {
            throw new InvalidDataException($"Pollinations returned an empty {operation} response.");
        }

        var parsed = JsonSerializer.Deserialize<PollinationsImageResponse>(
            Encoding.UTF8.GetString(payload), JsonOptions)
            ?? throw new InvalidDataException($"Pollinations returned an invalid {operation} response.");
        if (parsed.Data is null || parsed.Data.Count == 0)
        {
            throw new InvalidDataException($"Pollinations returned no images for {operation}.");
        }

        var usage = parsed.Usage is { } u && (u.InputTokens is not null || u.OutputTokens is not null || u.TotalTokens is not null)
            ? new GenerationUsage(u.InputTokens, u.OutputTokens, u.TotalTokens)
            : null;
        var images = new List<GeneratedImage>(parsed.Data.Count);
        foreach (var item in parsed.Data)
        {
            byte[] bytes;
            string itemContentType;
            if (!string.IsNullOrWhiteSpace(item.Base64))
            {
                try
                {
                    bytes = Convert.FromBase64String(item.Base64);
                }
                catch (FormatException ex)
                {
                    throw new InvalidDataException("Pollinations returned invalid base64 image content.", ex);
                }

                itemContentType = ContentType(item.OutputFormat);
            }
            else if (!string.IsNullOrWhiteSpace(item.Url))
            {
                (bytes, itemContentType) = await DownloadAsync(item.Url, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidDataException("Pollinations image response contained neither b64_json nor url.");
            }

            images.Add(new GeneratedImage(
                bytes,
                itemContentType,
                item.RevisedPrompt,
                requestId,
                "provider-checked",
                Usage: usage).WithDimensionsFromContent());
        }

        return Result(images, requestId);
    }

    private async Task<(byte[] Content, string ContentType)> DownloadAsync(
        string url,
        CancellationToken cancellationToken)
    {
        // The shared client carries the bearer key as a default header, which a per-request null cannot remove, so a result URL
        // (a host the provider response names, not the configured endpoint) is fetched with a client that has no credentials
        // and never follows a redirect. Only absolute http(s) URLs are accepted.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidDataException("Pollinations returned an image URL that is not an absolute http(s) URL.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await (downloadClient ?? SharedDownloadClient.Value).SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await PollinationsTransport.CreateExceptionAsync(response, "image download", cancellationToken).ConfigureAwait(false);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            throw new InvalidDataException("Pollinations image URL returned empty content.");
        }

        return (bytes, response.Content.Headers.ContentType?.MediaType ?? "image/png");
    }

    private ImageGenerationResult Result(IReadOnlyList<GeneratedImage> images, string? requestId)
        => new(images, "pollinations", options.ImageModel);

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    private static string MapSize(string? aspectRatio)
        => aspectRatio?.Trim() switch
        {
            "16:9" => "1536x1024",
            "9:16" => "1024x1536",
            "1:1" => "1024x1024",
            _ => "1024x1024"
        };

    private static string ContentType(string? format)
        => format?.Trim().ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            _ => "image/png"
        };

    private static string FileNameFor(string? contentType)
        => contentType?.ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => "input.jpg",
            "image/webp" => "input.webp",
            _ => "input.png"
        };

    private static void AddOptional(MultipartFormDataContent content, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            content.Add(new StringContent(value), name);
        }
    }
}
