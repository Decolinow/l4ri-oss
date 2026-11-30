using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Transport;

namespace Lari.AI.Providers.Pollinations.Media;

/// <summary>
/// Video generation (text-to-video and image-to-video) over the Pollinations <c>GET video/{prompt}</c> endpoint, which returns the video bytes directly.
/// The prompt and options travel in the URL; reference images are inlined as data URIs. Requests are sent once, bounded by
/// <see cref="PollinationsOptions.VideoTimeoutSeconds"/>.
/// </summary>
public sealed class PollinationsVideoGenerationClient : IVideoGenerationClient, IImageToVideoGenerationClient
{
    private readonly PollinationsOptions options;
    private readonly HttpClient httpClient;

    /// <summary>Creates the client and configures the shared HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint, video model and timeout. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">HTTP client to use. Must not be <see langword="null"/>; it is not disposed by this class.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public PollinationsVideoGenerationClient(PollinationsOptions options, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        this.options = options;
        this.httpClient = httpClient;
        PollinationsTransport.ConfigureHttpClient(httpClient, options);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Uses <see cref="PollinationsOptions.VideoModel"/>. Duration is at least 1 second and the aspect ratio defaults to <c>16:9</c>. Any reference must
    /// be materialized (otherwise <see cref="ArgumentException"/>); all references are sent in the <c>image</c> query parameter, separated by <c>|</c>.
    /// An empty body throws <see cref="InvalidDataException"/>; a failed status throws <see cref="Exceptions.PollinationsException"/>.
    /// </remarks>
    public async Task<VideoGenerationResult> GenerateAsync(
        VideoGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.References.Any(reference => !reference.IsMaterialized))
        {
            throw new ArgumentException(
                "Pollinations image-to-video references must be materialized before invocation.",
                nameof(request));
        }

        var referenceDataUris = request.References
            .Select(reference => PollinationsTransport.BuildDataUri(reference.ContentType, reference.Content!))
            .ToArray();
        return await GenerateCoreAsync(
            request.Prompt,
            request.DurationSeconds,
            request.AspectRatio,
            request.GenerateAudio,
            referenceDataUris,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Sends the single image as a data URI with audio disabled. An empty image or a blank prompt throws <see cref="ArgumentException"/>.</remarks>
    public Task<VideoGenerationResult> GenerateFromImageAsync(
        VideoImageGenerationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        if (request.Image is not { Length: > 0 })
        {
            throw new ArgumentException("Pollinations image-to-video input cannot be empty.", nameof(request));
        }

        var image = PollinationsTransport.BuildDataUri(request.ContentType, request.Image);
        return GenerateCoreAsync(
            request.Prompt,
            request.DurationSeconds,
            request.AspectRatio,
            generateAudio: false,
            [image],
            cancellationToken);
    }

    private async Task<VideoGenerationResult> GenerateCoreAsync(
        string prompt,
        int durationSeconds,
        string? aspectRatio,
        bool generateAudio,
        IReadOnlyList<string> images,
        CancellationToken cancellationToken)
    {
        var query = new List<string>
        {
            $"model={Uri.EscapeDataString(options.VideoModel)}",
            $"duration={Math.Max(1, durationSeconds)}",
            $"aspectRatio={Uri.EscapeDataString(string.IsNullOrWhiteSpace(aspectRatio) ? "16:9" : aspectRatio)}",
            $"audio={generateAudio.ToString().ToLowerInvariant()}"
        };
        if (images.Count > 0)
        {
            query.Add($"image={Uri.EscapeDataString(string.Join('|', images))}");
        }

        var path = $"video/{Uri.EscapeDataString(prompt)}?{string.Join('&', query)}";
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, options.VideoTimeoutSeconds);
        using var response = await PollinationsTransport.SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Get, BuildUri(path)),
            options,
            timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await PollinationsTransport.CreateExceptionAsync(response, "video generation", timeout.Token).ConfigureAwait(false);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            throw new InvalidDataException("Pollinations returned an empty video.");
        }

        return new VideoGenerationResult(
            new GeneratedVideo(
                bytes,
                response.Content.Headers.ContentType?.MediaType ?? "video/mp4",
                Math.Max(1, durationSeconds),
                response.Headers.TryGetValues("x-request-id", out var requestIds) ? requestIds.FirstOrDefault() : null,
                "provider-checked",
                SourceUri: response.RequestMessage?.RequestUri?.ToString()),
            "pollinations",
            options.VideoModel);
    }

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");
}
