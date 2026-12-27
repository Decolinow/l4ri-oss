using Lari.AI.Core.Generation.Download;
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
    // The result URL is named by the provider response, so the connection refuses a private, link-local or metadata address.
    private static readonly Lazy<HttpClient> SharedDownloadClient = new(() => new HttpClient(SafeMediaHttpHandler.Create()));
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
    /// Uses <see cref="ImageGenerationRequest.ModelId"/> when the request names one, else <see cref="PollinationsOptions.ImageModel"/>. The aspect ratio maps to <c>1536x1024</c> (3:2 exactly, 16:9 approximated, and the result then carries a warning),
    /// <c>1024x1536</c> (2:3 exactly, 9:16 approximated) or <c>1024x1024</c> (1:1 or empty); any other ratio throws <see cref="ArgumentException"/> listing the accepted ones. With exactly one materialized reference image the call is delegated to
    /// <see cref="EditAsync"/>; more than one reference, or a reference that is not materialized, throws <see cref="ArgumentException"/>.
    /// </remarks>
    public async Task<ImageGenerationResult> GenerateAsync(
        ImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        var model = ImageModelIds.Resolve(request.ModelId, options.ImageModel);
        if (request.References.Count > 0)
        {
            if (request.References.Count > 1 || request.References.Any(reference => !reference.IsMaterialized))
            {
                throw new ArgumentException(
                    "Pollinations image conditioning requires one materialized reference image.",
                    nameof(request));
            }

            var reference = request.References[0];
            return await EditCoreAsync(
                model,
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
            model,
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

        var generated = await ParseResponseAsync(response, "image generation", model, timeout.Token).ConfigureAwait(false);
        return request.AspectRatio?.Trim() switch
        {
            "16:9" => generated with { Warnings = ["The aspect ratio 16:9 was approximated as 3:2 (1536x1024)."] },
            "9:16" => generated with { Warnings = ["The aspect ratio 9:16 was approximated as 2:3 (1024x1536)."] },
            _ => generated
        };
    }

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> when the prompt is blank or the image is empty. Non-success responses throw <see cref="Exceptions.PollinationsException"/>; an empty or unparsable body throws <see cref="InvalidDataException"/>.</remarks>
    public Task<ImageGenerationResult> EditAsync(
        ImageEditRequest request,
        CancellationToken cancellationToken = default)
        => EditCoreAsync(options.ImageModel, request, cancellationToken);

    private async Task<ImageGenerationResult> EditCoreAsync(
        string model,
        ImageEditRequest request,
        CancellationToken cancellationToken)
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
                content.Add(new StringContent(model), "model");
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

        return await ParseResponseAsync(response, "image edit", model, timeout.Token).ConfigureAwait(false);
    }

    private async Task<ImageGenerationResult> ParseResponseAsync(
        HttpResponseMessage response,
        string operation,
        string model,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw await PollinationsTransport.CreateExceptionAsync(response, operation, cancellationToken).ConfigureAwait(false);
        }

        var contentType = response.Content.Headers.ContentType?.MediaType;
        var payload = await PollinationsMediaGuards.ReadBoundedAsync(
            response.Content, options.MaxDownloadBytes, "image response", cancellationToken).ConfigureAwait(false);
        var requestId = response.Headers.TryGetValues("x-request-id", out var requestIds)
            ? requestIds.FirstOrDefault()
            : null;

        if (contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
        {
            var sniffed = PollinationsMediaGuards.SniffImageType(payload)
                ?? throw new InvalidDataException($"Pollinations returned a {operation} response that is not an image.");
            return Result([new GeneratedImage(payload, sniffed, ProviderRequestId: requestId).WithDimensionsFromContent()], model);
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

                itemContentType = PollinationsMediaGuards.SniffImageType(bytes)
                    ?? throw new InvalidDataException("Pollinations returned base64 content that is not an image.");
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

        return Result(images, model);
    }

    private async Task<(byte[] Content, string ContentType)> DownloadAsync(
        string url,
        CancellationToken cancellationToken)
    {
        // The shared client carries the bearer key as a default header, which a per-request null cannot remove, so a result URL
        // (a host the provider response names, not the configured endpoint) is fetched with a client that has no credentials
        // and never follows a redirect. Only absolute https URLs are accepted.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("Pollinations returned an image URL that is not an absolute https URL.");
        }

        // The host of the endpoint and the operator's list are the only places a result may come from; the file must be an image.
        var hosts = options.DownloadHostAllowlist.Append(new Uri(options.BaseUrl).Host).ToArray();
        var downloader = new SafeMediaDownloader(
            new SafeMediaDownloadPolicy("Pollinations", hosts, options.MaxDownloadBytes, options.MaxDownloadBytes),
            downloadClient ?? SharedDownloadClient.Value);
        var media = await downloader.DownloadAsync(uri, MediaKind.Image, cancellationToken).ConfigureAwait(false);
        return (media.Content, media.ContentType);
    }

    private static ImageGenerationResult Result(IReadOnlyList<GeneratedImage> images, string model)
        => new(images, "pollinations", model);

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    private static string MapSize(string? aspectRatio)
        => aspectRatio?.Trim() switch
        {
            null or "" or "1:1" => "1024x1024",
            "3:2" or "16:9" => "1536x1024",
            "2:3" or "9:16" => "1024x1536",
            var other => throw new ArgumentException(
                $"Pollinations images do not support the aspect ratio '{other}'. Supported ratios: 1:1, 3:2, 2:3, 16:9 (approximated as 3:2), 9:16 (approximated as 2:3).", nameof(aspectRatio))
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
