using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Providers.VoiceStudio.Http;

namespace Lari.AI.Providers.VoiceStudio.VoiceCloning;

/// <summary>Creates local VoiceStudio profiles from consented reference audio via <c>POST /profiles</c>.</summary>
internal sealed class VoiceStudioVoiceCloningClient(
    VoiceStudioOptions options,
    VoiceStudioHttpTransport transport) : IVoiceCloningClient, IVoiceStudioServiceOperations
{
    public async Task<VoiceStudioServiceStatus> GetServiceStatusAsync(CancellationToken cancellationToken = default)
    {
        using var healthRequest = transport.CreateRequest(HttpMethod.Get, "health");
        using var health = await transport.SendProfileAsync(healthRequest, cancellationToken).ConfigureAwait(false);
        using var enginesRequest = transport.CreateRequest(HttpMethod.Get, "engines/tts");
        using var engines = await transport.SendProfileAsync(enginesRequest, cancellationToken).ConfigureAwait(false);
        return new VoiceStudioServiceStatus(
            ReadString(engines.RootElement, "active"),
            ReadString(engines.RootElement, "active_model"),
            ReadString(health.RootElement, "version"),
            await ReadModelLoadedAsync(cancellationToken).ConfigureAwait(false));
    }

    private async Task<bool?> ReadModelLoadedAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = transport.CreateRequest(HttpMethod.Get, "model/status");
            using var status = await transport.SendProfileAsync(request, cancellationToken).ConfigureAwait(false);
            return status.RootElement.ValueKind == JsonValueKind.Object
                && status.RootElement.TryGetProperty("loaded", out var loaded)
                && loaded.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? loaded.GetBoolean()
                    : null;
        }
        catch (VoiceStudioException)
        {
            return null;
        }
    }

    public async Task<bool> DeleteProfileAsync(string voiceProfileId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(voiceProfileId))
        {
            throw new ArgumentException("A voice profile id is required.", nameof(voiceProfileId));
        }

        using var request = transport.CreateRequest(HttpMethod.Delete, $"profiles/{Uri.EscapeDataString(voiceProfileId.Trim())}");
        return await transport.SendDeleteAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<VoiceProfileLibraryEntry>> ListProfilesAsync(
        CancellationToken cancellationToken = default)
    {
        using var request = transport.CreateRequest(HttpMethod.Get, "profiles");
        using var profiles = await transport.SendProfileAsync(request, cancellationToken).ConfigureAwait(false);
        var root = profiles.RootElement;
        var items = root.ValueKind == JsonValueKind.Array
            ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("profiles", out var listed)
                ? listed
                : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var paged)
                    ? paged
                    : default;
        if (items.ValueKind != JsonValueKind.Array)
        {
            throw new VoiceStudioException("VoiceStudio returned an invalid voice profile list.");
        }

        var result = new List<VoiceProfileLibraryEntry>();
        foreach (var item in items.EnumerateArray())
        {
            var id = ReadString(item, "id") ?? ReadString(item, "voice_id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            result.Add(new VoiceProfileLibraryEntry(
                id,
                ReadString(item, "name") ?? id,
                ReadString(item, "kind") ?? "clone",
                ReadString(item, "language"),
                ReadString(item, "ref_text"),
                ReadString(item, "instruct"),
                ReadString(item, "engine")));
        }

        return result;
    }

    public async Task<VoiceProfileReferenceAudio> GetReferenceAudioAsync(
        string voiceProfileId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(voiceProfileId))
        {
            throw new ArgumentException("A voice profile id is required.", nameof(voiceProfileId));
        }

        using var request = transport.CreateRequest(
            HttpMethod.Get, $"profiles/{Uri.EscapeDataString(voiceProfileId.Trim())}/audio");
        var result = await transport.SendAudioAsync(request, cancellationToken).ConfigureAwait(false);
        return new VoiceProfileReferenceAudio(result.Content, result.ContentType);
    }

    public async Task<VoiceCloningResult> CloneAsync(
        VoiceCloningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("A name is required for the cloned voice.", nameof(request));
        }

        if (request.ReferenceAudio is null || request.ReferenceAudio.Length == 0)
        {
            throw new ArgumentException("A non-empty reference recording is required.", nameof(request));
        }

        if (request.ReferenceAudio.LongLength > options.MaxRequestBytes)
        {
            throw new ArgumentException(
                $"The reference recording is larger than the configured {options.MaxRequestBytes}-byte limit.", nameof(request));
        }

        if (!MediaTypeHeaderValue.TryParse(request.ReferenceAudioContentType, out var mediaType)
            || mediaType.MediaType is null
            || !mediaType.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The reference recording must have an audio content type.", nameof(request));
        }

        using var form = new MultipartFormDataContent();
        AddText(form, "name", request.Name.Trim());
        AddText(form, "kind", "clone");
        AddText(form, "ref_text", request.ReferenceText?.Trim() ?? string.Empty);
        AddText(form, "instruct", request.Instructions?.Trim() ?? string.Empty);
        AddText(form, "language", string.IsNullOrWhiteSpace(request.Language) ? "Auto" : request.Language.Trim());
        if (request.Seed is { } seed)
        {
            AddText(form, "seed", seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var audio = new ByteArrayContent(request.ReferenceAudio);
        audio.Headers.ContentType = mediaType;
        form.Add(audio, "ref_audio", SafeFileName(request.ReferenceAudioFileName));
        using var message = transport.CreateRequest(HttpMethod.Post, "profiles");
        message.Content = form;
        using var profile = await transport.SendProfileAsync(message, cancellationToken).ConfigureAwait(false);
        var root = profile.RootElement;
        var id = ReadString(root, "id") ?? ReadString(root, "profile_id");
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new VoiceStudioException("VoiceStudio created a profile without returning its id.");
        }

        return new VoiceCloningResult(id, ReadString(root, "name") ?? request.Name.Trim(), "voicestudio");
    }

    private static void AddText(MultipartFormDataContent form, string name, string value)
        => form.Add(new StringContent(value), name);

    private static string SafeFileName(string? fileName)
    {
        var basename = (fileName ?? string.Empty).Replace('\\', '/').Split('/').LastOrDefault();
        return string.IsNullOrWhiteSpace(basename) ? "reference-audio.wav" : basename;
    }

    private static string? ReadString(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
}
