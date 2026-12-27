using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Http;

namespace Lari.AI.Providers.VoiceStudio.Speech;

/// <summary>OpenAI-compatible speech synthesis against a local VoiceStudio service.</summary>
internal sealed class VoiceStudioSpeechSynthesisClient(
    VoiceStudioOptions options,
    VoiceStudioHttpTransport transport) : ISpeechSynthesisClient
{
    public async Task<SpeechSynthesisResult> SynthesizeAsync(
        SpeechSynthesisRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var voiceId = request.VoiceProfileId?.Trim();
        if (string.IsNullOrWhiteSpace(voiceId))
        {
            throw new ArgumentException("VoiceStudio requires a saved voice profile id.", nameof(request));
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

        var outputFormat = string.IsNullOrWhiteSpace(request.OutputFormat) ? options.OutputFormat : request.OutputFormat.Trim();
        if (!VoiceStudioConfigReader.IsSupportedOutputFormat(outputFormat))
        {
            throw new ArgumentException("VoiceStudio output format must be mp3, opus, aac, flac, wav or pcm.", nameof(request));
        }

        var modelId = string.IsNullOrWhiteSpace(request.ModelId) ? options.ModelId : request.ModelId.Trim();
        var payload = new Dictionary<string, object?>
        {
            ["input"] = request.Text,
            ["voice"] = voiceId,
            ["response_format"] = outputFormat
        };
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            payload["model"] = modelId;
        }

        if (!string.IsNullOrWhiteSpace(request.LanguageCode))
        {
            payload["language"] = request.LanguageCode.Trim();
        }

        if (request.Settings is not null)
        {
            if (TrySetting(request.Settings, "instructions", out var instructions)
                || TrySetting(request.Settings, "instruct", out instructions))
            {
                payload["instructions"] = instructions;
            }

            if (TrySetting(request.Settings, "speed", out var speed)
                && double.TryParse(speed, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedSpeed))
            {
                payload["speed"] = parsedSpeed;
            }
        }

        using var message = transport.CreateRequest(HttpMethod.Post, "v1/audio/speech");
        message.Content = System.Net.Http.Json.JsonContent.Create(payload);
        var result = await transport.SendAudioAsync(message, cancellationToken).ConfigureAwait(false);
        return new SpeechSynthesisResult(
            StorageKey: string.Empty,
            ContentType: result.ContentType,
            ProviderName: "voicestudio",
            ModelId: string.IsNullOrWhiteSpace(modelId) ? null : modelId,
            Content: result.Content,
            DurationSeconds: AudioDuration.TryReadSeconds(result.Content, result.ContentType));
    }

    private static bool TrySetting(IReadOnlyDictionary<string, string> settings, string key, out string value)
    {
        var match = settings.FirstOrDefault(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        value = match.Value;
        return !string.IsNullOrWhiteSpace(match.Key) && !string.IsNullOrWhiteSpace(value);
    }
}
