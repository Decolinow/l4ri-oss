using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Wire;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Providers.GoogleGemini.Media;

/// <summary>
/// Gemini text to speech through the Interactions API (see <c>GeminiSpeechWire</c> for the documented request and the
/// choices made). The service answers 16-bit PCM at 24 kHz; the client returns it as a mono 16-bit <c>audio/wav</c> file (or as
/// raw PCM, <c>audio/L16;rate=24000</c>, when <see cref="SpeechSynthesisRequest.OutputFormat"/> is <c>pcm</c>).
/// <para>
/// The voice is <see cref="SpeechSynthesisRequest.VoiceProfileId"/> (a prebuilt name such as <c>Kore</c> or a <c>voice_...</c> id) or the
/// module <c>DefaultVoiceId</c>. The delivery style is the request setting <c>style</c> (a short description such as "calm and warm",
/// sent as the documented <c>speech_metadata.style</c>; stage directions belong there, never in the text, which is read verbatim).
/// The language is detected by the service from the text (pt-BR works without a field), so <see cref="SpeechSynthesisRequest.LanguageCode"/>
/// is accepted and not sent. A call is billed once; a 5xx answer or a timeout after the request left is
/// <see cref="GeminiException.IsOutcomeUnknown"/> and is never replayed. The API key is only the <c>x-goog-api-key</c> header and never appears in a message or a log.
/// </para>
/// </summary>
public sealed class GeminiSpeechClient(GeminiOptions options, HttpClient httpClient, ILogger? logger = null) : ISpeechSynthesisClient
{
    private const int MaxTextCharacters = 8000;
    private const int MaxStyleCharacters = 1000;

    private readonly GeminiRequestSender _sender = new(options, httpClient);

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> for an invalid request (before any call) and <see cref="GeminiException"/> for a service failure.</remarks>
    public async Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            throw new ArgumentException("The text to speak is empty.", nameof(request));
        }

        if (request.Text.Length > MaxTextCharacters)
        {
            throw new ArgumentException($"The text has {request.Text.Length} characters; the limit is {MaxTextCharacters}.", nameof(request));
        }

        var model = string.IsNullOrWhiteSpace(request.ModelId) ? options.SpeechModel : request.ModelId.Trim();
        if (!GeminiRules.IsModelId(model))
        {
            throw new ArgumentException("The speech model must be a model id of letters, digits, dot, underscore and hyphen.", nameof(request));
        }

        var voice = string.IsNullOrWhiteSpace(request.VoiceProfileId) ? options.SpeechVoice : request.VoiceProfileId.Trim();
        if (!GeminiRules.IsVoiceId(voice))
        {
            throw new ArgumentException("The voice must be a voice name or id of letters, digits, underscore and hyphen.", nameof(request));
        }

        var raw = request.OutputFormat?.Trim().ToLowerInvariant() switch
        {
            null or "" or "wav" => false,
            "pcm" => true,
            _ => throw new ArgumentException($"The output format '{request.OutputFormat}' is not supported; use wav or pcm.", nameof(request))
        };

        string? style = null;
        if (request.Settings is not null && request.Settings.TryGetValue("style", out var rawStyle) && !string.IsNullOrWhiteSpace(rawStyle))
        {
            style = rawStyle.Trim();
            if (style.Length > MaxStyleCharacters)
            {
                throw new ArgumentException($"The style has {style.Length} characters; the limit is {MaxStyleCharacters}.", nameof(request));
            }
        }

        var body = GeminiSpeechWire.Build(options, new GeminiSpeechCall(model, voice, request.Text, style));
        if (body.Length > options.MaxRequestBytes)
        {
            throw new ArgumentException($"The request is {body.Length} bytes, above the {options.MaxRequestBytes} byte cap.", nameof(request));
        }

        GeminiSpeechOutput output;
        try
        {
            var response = await _sender.SendAsync(
                () => _sender.Create(HttpMethod.Post, GeminiSpeechWire.Path, body),
                options.SpeechTimeoutSeconds,
                options.MaxResponseBytes + 4096,
                cancellationToken,
                serverErrorIsOutcomeUnknown: true).ConfigureAwait(false);
            output = GeminiSpeechWire.Parse(options, response.Body);
        }
        catch (GeminiException exception)
        {
            logger?.LogWarning(
                "Gemini speech call failed: model {Model}, status {Status}, code {Code}, detail: {Detail}",
                model, exception.StatusCode is { } status ? (int)status : 0, exception.Code, exception.Message);
            throw new GeminiException(
                exception.Category,
                $"Gemini speech call failed (model {model}): {exception.Message}",
                exception.StatusCode,
                exception.RetryAfter,
                exception.IsOutcomeUnknown,
                exception);
        }

        var seconds = (int)Math.Ceiling(output.Pcm.Length / (double)(output.SampleRate * 2));
        return new SpeechSynthesisResult(
            StorageKey: string.Empty,
            ContentType: raw ? $"audio/L16;rate={output.SampleRate}" : "audio/wav",
            ProviderName: GeminiOptions.ProviderName,
            ModelId: model,
            Content: raw ? output.Pcm : GeminiSpeechWire.ToWav(output.Pcm, output.SampleRate),
            ProviderRequestId: output.RequestId,
            DurationSeconds: seconds,
            Usage: output.Usage);
    }
}
