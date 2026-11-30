using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Http;

namespace Lari.AI.Providers.ElevenLabs.VoiceDesign;

/// <summary>
/// ElevenLabs voice design in two steps: <c>POST /v1/text-to-voice/design</c> returns audio previews and creates
/// nothing; <c>POST /v1/text-to-voice</c> creates the voice of the preview a human chose. There is no reference-audio
/// field: cloning a real voice is outside this client. The <c>preview_url</c> of a created voice is returned as it
/// came and is never fetched.
/// </summary>
public sealed class ElevenLabsVoiceDesignClient(ElevenLabsOptions options, HttpClient httpClient) : IVoiceDesignClient
{
    private const string ProviderName = "elevenlabs";
    private const int MinimumPreviewTextCharacters = 100;
    private const int MaximumPreviewTextCharacters = 1000;

    private readonly ElevenLabsRequestSender sender = new(options, httpClient);

    /// <inheritdoc />
    /// <remarks>
    /// Calls <c>POST /v1/text-to-voice/design</c>. Throws <see cref="ArgumentException"/> when the description is blank, or when
    /// automatic text generation is off and the preview text is not 100 to 1000 characters long. Previews without an id or audio
    /// are skipped; an answer with no preview at all is an error.
    /// </remarks>
    public async Task<VoiceDesignResult> DesignAsync(
        VoiceDesignRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Description))
        {
            throw new ArgumentException("The voice description cannot be blank.", nameof(request));
        }

        if (!request.AutoGenerateText)
        {
            var length = request.PreviewText?.Length ?? 0;
            if (length is < MinimumPreviewTextCharacters or > MaximumPreviewTextCharacters)
            {
                throw new ArgumentException(
                    $"The preview text must have {MinimumPreviewTextCharacters} to {MaximumPreviewTextCharacters} characters (it has {length}), or automatic text generation must be on.",
                    nameof(request));
            }
        }

        var modelId = string.IsNullOrWhiteSpace(request.ModelId) ? options.DesignModelId : request.ModelId.Trim();
        var outputFormat = string.IsNullOrWhiteSpace(request.OutputFormat) ? options.DesignOutputFormat : request.OutputFormat.Trim();
        var body = new Dictionary<string, object?>
        {
            ["voice_description"] = request.Description,
            ["model_id"] = modelId,
            ["should_enhance"] = false
        };
        if (request.AutoGenerateText)
        {
            body["auto_generate_text"] = true;
        }
        else
        {
            body["text"] = request.PreviewText;
        }

        if (request.Loudness is { } loudness)
        {
            body["loudness"] = loudness;
        }

        if (request.GuidanceScale is { } guidance)
        {
            body["guidance_scale"] = guidance;
        }

        if (request.Seed is { } seed)
        {
            body["seed"] = seed;
        }

        var uri = new Uri(
            $"{options.BaseUrl.TrimEnd('/')}/v1/text-to-voice/design?output_format={Uri.EscapeDataString(outputFormat)}");
        return await sender.SendAsync(
            () => BuildPost(uri, body),
            async (response, token) =>
            {
                var json = await ElevenLabsResponseReader.ReadBoundedAsync(response.Content, options.MaxResponseBytes, token)
                    .ConfigureAwait(false);
                return MapPreviews(json, modelId);
            },
            notFoundSubject: null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Calls <c>POST /v1/text-to-voice</c>. Throws <see cref="ArgumentException"/> when the name, description or generated voice
    /// id is blank. An unknown preview id (404) is reported as an error that names the preview.
    /// </remarks>
    public async Task<VoiceCreationResult> CreateVoiceAsync(
        VoiceCreationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.Description)
            || string.IsNullOrWhiteSpace(request.GeneratedVoiceId))
        {
            throw new ArgumentException("A voice needs a name, a description and the id of a chosen preview.", nameof(request));
        }

        var body = new Dictionary<string, object?>
        {
            ["voice_name"] = request.Name,
            ["voice_description"] = request.Description,
            ["generated_voice_id"] = request.GeneratedVoiceId
        };
        if (request.Labels is { Count: > 0 })
        {
            body["labels"] = request.Labels;
        }

        var uri = new Uri($"{options.BaseUrl.TrimEnd('/')}/v1/text-to-voice");
        return await sender.SendAsync(
            () => BuildPost(uri, body),
            async (response, token) =>
            {
                var json = await ElevenLabsResponseReader.ReadBoundedAsync(response.Content, options.MaxResponseBytes, token)
                    .ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                var voiceId = Text(root, "voice_id");
                if (string.IsNullOrWhiteSpace(voiceId))
                {
                    throw new InvalidDataException("ElevenLabs did not return the id of the created voice.");
                }

                return new VoiceCreationResult(voiceId, Text(root, "name"), Text(root, "preview_url"), ProviderName);
            },
            notFoundSubject: $"Preview '{request.GeneratedVoiceId}'",
            cancellationToken).ConfigureAwait(false);
    }

    private HttpRequestMessage BuildPost(Uri uri, Dictionary<string, object?> body)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, uri) { Content = JsonContent.Create(body) };
        message.Headers.TryAddWithoutValidation("xi-api-key", options.ApiKey);
        return message;
    }

    private static VoiceDesignResult MapPreviews(byte[] json, string modelId)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var previews = new List<VoiceDesignPreview>();
        if (root.TryGetProperty("previews", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var id = Text(item, "generated_voice_id");
                var audio = Text(item, "audio_base_64");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(audio))
                {
                    continue;
                }

                var duration = item.TryGetProperty("duration_secs", out var secs) && secs.ValueKind == JsonValueKind.Number
                    ? secs.GetDouble()
                    : 0;
                previews.Add(new VoiceDesignPreview(
                    id,
                    Convert.FromBase64String(audio),
                    Text(item, "media_type") ?? "audio/mpeg",
                    duration,
                    Text(item, "language")));
            }
        }

        if (previews.Count == 0)
        {
            throw new InvalidDataException("ElevenLabs returned no voice previews.");
        }

        return new VoiceDesignResult(previews, Text(root, "text") ?? string.Empty, ProviderName, modelId);
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
}
