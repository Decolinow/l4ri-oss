using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Http;

namespace Lari.AI.Providers.LocalSpeech.Transcription;

internal sealed class LocalSpeechTranscriptionClient(LocalSpeechConnection connection, LocalSpeechTransport transport) : ITranscriptionClient
{
    public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Audio is not { Length: > 0 })
        {
            throw new ArgumentException("There is no audio to transcribe.", nameof(request));
        }

        if (request.Audio.Length > connection.Options.MaxAudioBytes)
        {
            throw new ArgumentException(
                $"The audio has {request.Audio.Length} bytes; the limit is {connection.Options.MaxAudioBytes}.", nameof(request));
        }

        var path = string.IsNullOrWhiteSpace(request.Language)
            ? "v1/transcriptions"
            : $"v1/transcriptions?language={Uri.EscapeDataString(request.Language.Trim())}";
        using var content = new ByteArrayContent(request.Audio);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");
        var response = await transport.PostAsync(path, content, cancellationToken).ConfigureAwait(false);

        try
        {
            using var json = JsonDocument.Parse(response.Content);
            var root = json.RootElement;
            var segments = root.TryGetProperty("segments", out var items)
                ? items.EnumerateArray().Select(item => new TranscriptionSegment(
                    item.GetProperty("startMs").GetDouble() / 1000,
                    item.GetProperty("endMs").GetDouble() / 1000,
                    item.GetProperty("text").GetString() ?? string.Empty)).ToList()
                : [];
            double? seconds = root.TryGetProperty("durationMs", out var duration) ? duration.GetDouble() / 1000 : null;
            return new TranscriptionResult(
                root.GetProperty("text").GetString() ?? string.Empty,
                segments,
                VoiceEngineOptions.LocalModuleName,
                ModelId: root.TryGetProperty("model", out var model) ? model.GetString() : null,
                Language: root.TryGetProperty("language", out var language) ? language.GetString() : null,
                DurationSeconds: seconds,
                Usage: new GenerationUsage(DurationSeconds: seconds));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The voice service returned an invalid transcription.", exception);
        }
    }
}
