using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Http;

namespace Lari.AI.Providers.LocalSpeech.Speech;

internal sealed class LocalSpeechSynthesisClient(LocalSpeechConnection connection, LocalSpeechTransport transport) : ISpeechSynthesisClient
{
    public async Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Text))
        {
            throw new ArgumentException("The text to speak cannot be blank.", nameof(request));
        }

        if (request.Text.Length > connection.Options.MaxTextCharacters)
        {
            throw new ArgumentException(
                $"The text has {request.Text.Length} characters; the limit is {connection.Options.MaxTextCharacters}.", nameof(request));
        }

        var format = string.IsNullOrWhiteSpace(request.OutputFormat) ? "wav" : request.OutputFormat.Trim().ToLowerInvariant();
        format = format == "opus" ? "ogg" : format;
        if (format is not ("wav" or "pcm" or "ogg"))
        {
            throw new ArgumentException("The voice service output format must be wav, pcm, ogg or opus.", nameof(request));
        }

        // Absent members are left out: the service refuses null values.
        var payload = new Dictionary<string, object> { ["text"] = request.Text, ["format"] = format };
        var language = request.LanguageCode?.Trim();
        var voice = request.VoiceProfileId?.Trim();
        if (string.IsNullOrEmpty(voice) && (string.IsNullOrEmpty(language) || language.StartsWith("pt", StringComparison.OrdinalIgnoreCase)))
        {
            voice = connection.Options.DefaultVoice;
        }

        if (!string.IsNullOrEmpty(voice))
        {
            payload["voice"] = voice;
        }

        if (!string.IsNullOrEmpty(language))
        {
            payload["language"] = language;
        }

        if (request.Settings is not null
            && request.Settings.TryGetValue(VoiceSynthesisSettings.Speed, out var speed)
            && double.TryParse(speed, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate))
        {
            payload["speed"] = rate;
        }

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var response = await transport.PostAsync("v1/speech", content, cancellationToken).ConfigureAwait(false);
        if (response.Content.Length == 0)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The voice service returned no audio.");
        }

        double? seconds = response.DurationMilliseconds / 1000d;
        return new SpeechSynthesisResult(
            StorageKey: string.Empty,
            ContentType: response.ContentType ?? $"audio/{format}",
            ProviderName: VoiceEngineOptions.LocalModuleName,
            Content: response.Content,
            DurationSeconds: seconds is null ? null : (int)Math.Ceiling(seconds.Value),
            Usage: new GenerationUsage(DurationSeconds: seconds, Characters: request.Text.Length));
    }
}
