using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Transport;

namespace Lari.AI.Providers.Pollinations.Media;

/// <summary>
/// Adapts Pollinations' binary TTS response to the speech port. The audio is returned
/// in <see cref="SpeechSynthesisResult.Content"/> and the storage key stays empty, so a
/// caller never stores or logs a data URI.
/// </summary>
public sealed class PollinationsSpeechSynthesisClient : ISpeechSynthesisClient
{
    private readonly PollinationsOptions options;
    private readonly HttpClient httpClient;

    /// <summary>Creates the client and configures the shared HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint, speech model and timeout. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">HTTP client to use. Must not be <see langword="null"/>; it is not disposed by this class.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public PollinationsSpeechSynthesisClient(PollinationsOptions options, HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        this.options = options;
        this.httpClient = httpClient;
        PollinationsTransport.ConfigureHttpClient(httpClient, options);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Posts to <c>v1/audio/speech</c> once (no retry), bounded by <see cref="PollinationsOptions.AudioTimeoutSeconds"/>. The model is the request model or
    /// <see cref="PollinationsOptions.SpeechModel"/>; the voice defaults to <c>nova</c> and the format to <c>mp3</c>. Blank text throws
    /// <see cref="ArgumentException"/>; a failed status throws <see cref="Exceptions.PollinationsException"/>; an empty body throws <see cref="InvalidDataException"/>.
    /// </remarks>
    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Text);
        var body = JsonSerializer.Serialize(new
        {
            model = request.ModelId ?? options.SpeechModel,
            input = request.Text,
            voice = string.IsNullOrWhiteSpace(request.VoiceProfileId) ? "nova" : request.VoiceProfileId,
            response_format = request.OutputFormat ?? "mp3"
        });
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, options.AudioTimeoutSeconds);

        using var response = await PollinationsTransport.SendWithRetryAsync(
            httpClient,
            () => new HttpRequestMessage(HttpMethod.Post, BuildUri("v1/audio/speech"))
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            },
            options,
            timeout.Token).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await PollinationsTransport.CreateExceptionAsync(response, "speech synthesis", timeout.Token).ConfigureAwait(false);
        }

        var content = await PollinationsMediaGuards.ReadBoundedAsync(
            response.Content, options.MaxDownloadBytes, "speech", timeout.Token).ConfigureAwait(false);
        if (content.Length == 0)
        {
            throw new InvalidDataException("Pollinations returned empty speech content.");
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "audio/mpeg";
        return new SpeechSynthesisResult(
            string.Empty,
            contentType,
            "pollinations",
            request.ModelId ?? options.SpeechModel,
            Content: content,
            DurationSeconds: AudioDuration.TryReadSeconds(content, contentType));
    }

    private Uri BuildUri(string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");
}
