using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Exceptions;
using Lari.AI.Providers.ElevenLabs.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ElevenLabs.Speech;

/// <summary>
/// The model list of the <c>elevenlabs-media</c> module: <c>GET /v1/models</c> with the tenant's key, under the same host
/// policy, timeout and retry rules as the speech client. A model that does text to speech is <c>speech</c>; one that only
/// converts a voice is <c>voice</c>; any other is <c>other</c>. Without a kind the speech models are listed.
/// </summary>
public sealed class ElevenLabsModelCatalog(
    IHttpClientFactory httpClientFactory,
    IOptions<ElevenLabsHostPolicy>? hostPolicy = null) : IMediaModelCatalog
{
    private const long MaxBytes = 2 * 1024 * 1024;

    /// <inheritdoc />
    public string ModuleName => "elevenlabs-media";

    /// <inheritdoc />
    /// <remarks>
    /// Reads the module parameters like the speech factory does. The answer is a list ordered by model id and de-duplicated by
    /// id (case-insensitive); each entry carries a <c>Kind</c> of <c>speech</c>, <c>voice</c> or <c>other</c>. A configuration
    /// that cannot be built is reported as an invalid-request <see cref="Lari.AI.Core.Shared.Errors.LariException"/>; a failed or
    /// unreadable answer is mapped to a <see cref="Lari.AI.Core.Shared.Errors.LariException"/> with a matching category and no
    /// provider detail in the message. The response is read up to 2 MiB.
    /// </remarks>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
    {
        ElevenLabsOptions options;
        try
        {
            options = ElevenLabsSpeechSynthesisClientFactory.BuildOptions(config, hostPolicy?.Value);
        }
        catch (ArgumentException ex)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The ElevenLabs module is not configured.", ex);
        }

        var sender = new ElevenLabsRequestSender(options, httpClientFactory.CreateClient(ElevenLabsMediaServiceExtensions.HttpClientName));
        try
        {
            var body = await sender.SendAsync(
                () =>
                {
                    var message = new HttpRequestMessage(HttpMethod.Get, options.BaseUrl.TrimEnd('/') + "/v1/models");
                    message.Headers.TryAddWithoutValidation("xi-api-key", options.ApiKey);
                    return message;
                },
                (response, token) => ElevenLabsResponseReader.ReadBoundedAsync(response.Content, MaxBytes, token),
                notFoundSubject: null,
                cancellationToken).ConfigureAwait(false);
            return Parse(body, kind);
        }
        catch (ElevenLabsException error)
        {
            throw new LariException(ToLari(error.Category), "The ElevenLabs model list could not be read.");
        }
        catch (JsonException ex)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The ElevenLabs model list is not valid JSON.", ex);
        }
    }

    internal static IReadOnlyList<LariModelInfo> Parse(byte[] json, string? kind)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var models = new List<LariModelInfo>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("model_id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                continue;
            }

            var id = idElement.GetString()!;
            var modelKind = Flag(item, "can_do_text_to_speech") ? "speech" : Flag(item, "can_do_voice_conversion") ? "voice" : "other";
            if (kind is null ? modelKind != "speech" : modelKind != kind)
            {
                continue;
            }

            var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nameElement.GetString())
                    ? nameElement.GetString()!
                    : id;
            var description = item.TryGetProperty("description", out var descriptionElement) && descriptionElement.ValueKind == JsonValueKind.String
                ? descriptionElement.GetString()
                : null;
            models.Add(new LariModelInfo(id, name, description, Kind: modelKind));
        }

        return models.DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase).OrderBy(model => model.Id, StringComparer.Ordinal).ToList();
    }

    private static bool Flag(JsonElement item, string name)
        => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static LariErrorCategory ToLari(ElevenLabsErrorCategory category) => category switch
    {
        ElevenLabsErrorCategory.Unauthorized => LariErrorCategory.Unauthorized,
        ElevenLabsErrorCategory.RateLimited => LariErrorCategory.RateLimited,
        ElevenLabsErrorCategory.InvalidRequest => LariErrorCategory.InvalidRequest,
        ElevenLabsErrorCategory.Unavailable => LariErrorCategory.ModelUnavailable,
        _ => LariErrorCategory.ProviderError
    };
}
