using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Exceptions;
using Lari.AI.Providers.ElevenLabs.Http;

namespace Lari.AI.Providers.ElevenLabs.Speech;

/// <summary>
/// ElevenLabs text-to-speech: <c>POST /v1/text-to-speech/{voice_id}</c> with the key in the <c>xi-api-key</c> header.
/// The response body is the audio itself, so it is read as bytes and never parsed as JSON. The API key is only ever
/// sent as a header: it is not put in the URL, a log line or an exception message.
/// </summary>
public sealed class ElevenLabsSpeechSynthesisClient(ElevenLabsOptions options, HttpClient httpClient) : ISpeechSynthesisClient
{
    private readonly ElevenLabsRequestSender sender = new(options, httpClient);

    private const string ProviderName = "elevenlabs";
    private const int MinimumAudioBytes = 1024;

    /// <summary>Models that honour <c>language_code</c>; the multilingual models ignore it.</summary>
    private static readonly HashSet<string> LanguageCodeModels =
        new(StringComparer.OrdinalIgnoreCase) { "eleven_flash_v2_5", "eleven_turbo_v2_5", "eleven_v3" };

    /// <inheritdoc />
    /// <remarks>
    /// The voice is <c>VoiceProfileId</c> of the request or else <c>DefaultVoiceId</c>; the model and output format also fall back
    /// to the options. The settings <c>stability</c>, <c>similarity_boost</c>, <c>style</c> and <c>speed</c> of the request override the
    /// options and <c>use_speaker_boost</c> defaults to true. <c>language_code</c> is sent only for the models that honour it.
    /// Throws <see cref="ArgumentException"/> for a missing voice, a blank or too long text, or a setting that is not a number
    /// or out of range. A response under 1024 bytes is treated as invalid. The character cost reported by ElevenLabs is returned
    /// as usage; the audio is returned in memory and nothing is stored.
    /// </remarks>
    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var voiceId = string.IsNullOrWhiteSpace(request.VoiceProfileId) ? options.DefaultVoiceId : request.VoiceProfileId.Trim();
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            throw new ArgumentException(
                "No voice was selected: set VoiceProfileId on the request or DefaultVoiceId on the module.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Text))
        {
            throw new ArgumentException("The text to speak cannot be blank.", nameof(request));
        }

        if (request.Text.Length > options.MaxTextCharacters)
        {
            throw new ArgumentException(
                $"The text has {request.Text.Length} characters; the limit is {options.MaxTextCharacters}.", nameof(request));
        }

        var modelId = string.IsNullOrWhiteSpace(request.ModelId) ? options.ModelId : request.ModelId.Trim();
        var outputFormat = string.IsNullOrWhiteSpace(request.OutputFormat) ? options.OutputFormat : request.OutputFormat.Trim();
        var body = new Dictionary<string, object?>
        {
            ["text"] = request.Text,
            ["model_id"] = modelId,
            ["voice_settings"] = new Dictionary<string, object?>
            {
                ["stability"] = Setting(request, "stability", options.Stability, 0, 1),
                ["similarity_boost"] = Setting(request, "similarity_boost", options.SimilarityBoost, 0, 1),
                ["style"] = Setting(request, "style", options.Style, 0, 1),
                ["speed"] = Setting(request, "speed", options.Speed, 0.7, 1.2),
                ["use_speaker_boost"] = BoolSetting(request, "use_speaker_boost", true)
            },
            ["apply_text_normalization"] = options.ApplyTextNormalization
        };
        if (!string.IsNullOrWhiteSpace(request.LanguageCode) && LanguageCodeModels.Contains(modelId))
        {
            body["language_code"] = request.LanguageCode.Trim();
        }

        var zeroRetention = request.ZeroRetention ?? options.ZeroRetention;
        var uri = new Uri(
            $"{options.BaseUrl.TrimEnd('/')}/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}?output_format={Uri.EscapeDataString(outputFormat)}"
            + (zeroRetention ? "&enable_logging=false" : string.Empty));
        HttpRequestMessage Build()
        {
            var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };
            message.Headers.TryAddWithoutValidation("xi-api-key", options.ApiKey);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            return message;
        }

        var call = sender.SendAsync(
            Build,
            async (response, token) =>
            {
                var audio = await ElevenLabsResponseReader.ReadBoundedAsync(response.Content, options.MaxResponseBytes, token)
                    .ConfigureAwait(false);
                if (audio.Length < MinimumAudioBytes)
                {
                    throw new InvalidDataException(
                        $"ElevenLabs returned {audio.Length} bytes, which is too small to be audio.");
                }

                var requestId = response.Headers.TryGetValues("request-id", out var ids) ? ids.FirstOrDefault() : null;
                var contentType = ResolveContentType(response, outputFormat);
                return new SpeechSynthesisResult(
                    StorageKey: string.Empty,
                    ContentType: contentType,
                    ProviderName: ProviderName,
                    ModelId: modelId,
                    Content: audio,
                    ProviderRequestId: requestId,
                    DurationSeconds: AudioDuration.TryReadSeconds(
                        audio, PcmRate(outputFormat) is { } rate ? $"audio/L16;rate={rate}" : contentType),
                    Usage: ReadCharacterCost(response));
            },
            $"Voice '{voiceId}'",
            cancellationToken);
        try
        {
            return await call.ConfigureAwait(false);
        }
        catch (ElevenLabsException exception) when (zeroRetention
            && exception.Category is ElevenLabsErrorCategory.InvalidRequest or ElevenLabsErrorCategory.Unauthorized)
        {
            throw new ElevenLabsException(
                "ElevenLabs refused a zero-retention request and it was not repeated. Zero retention needs an account that "
                    + $"allows it (enterprise); turn ZeroRetention off to speak with logging. {exception.Message}",
                exception.Category,
                exception.StatusCode,
                innerException: exception);
        }
    }

    private static GenerationUsage? ReadCharacterCost(HttpResponseMessage response)
        => response.Headers.TryGetValues("character-cost", out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cost)
            && cost >= 0
                ? new GenerationUsage(Characters: cost)
                : null;

    // An output format such as pcm_24000 is raw 16-bit mono PCM at the rate in its name.
    private static int? PcmRate(string outputFormat)
        => outputFormat.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(outputFormat.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate)
                ? rate
                : null;

    private static string ResolveContentType(HttpResponseMessage response, string outputFormat)
    {
        var declared = response.Content.Headers.ContentType?.MediaType;
        if (!string.IsNullOrWhiteSpace(declared) && declared.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            return declared;
        }

        return outputFormat switch
        {
            _ when outputFormat.StartsWith("mp3", StringComparison.OrdinalIgnoreCase) => "audio/mpeg",
            _ when outputFormat.StartsWith("opus", StringComparison.OrdinalIgnoreCase) => "audio/ogg",
            _ when outputFormat.StartsWith("wav", StringComparison.OrdinalIgnoreCase) => "audio/wav",
            _ => "application/octet-stream"
        };
    }

    private static double Setting(SpeechSynthesisRequest request, string key, double fallback, double min, double max)
    {
        var value = fallback;
        if (request.Settings is not null && request.Settings.TryGetValue(key, out var raw))
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                throw new ArgumentException($"The speech setting '{key}' is not a number.", nameof(request));
            }
        }

        if (value < min || value > max)
        {
            throw new ArgumentException(
                $"The speech setting '{key}' must be between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.",
                nameof(request));
        }

        return value;
    }

    private static bool BoolSetting(SpeechSynthesisRequest request, string key, bool fallback)
        => request.Settings is not null
            && request.Settings.TryGetValue(key, out var raw)
            && bool.TryParse(raw, out var parsed)
                ? parsed
                : fallback;
}
