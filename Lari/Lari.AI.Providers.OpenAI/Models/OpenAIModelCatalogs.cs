using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Providers.OpenAI.Speech;
using Lari.AI.Providers.OpenAI.Transcription;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.OpenAI.Models;

/// <summary>
/// Sorts an OpenAI-compatible model id into a kind. The <c>/models</c> endpoint reports no modality, so the kind comes from
/// the family of the id: the image, speech, transcription, embedding and video families OpenAI documents; a text family
/// (<c>gpt-*</c>, <c>o1</c>, <c>chatgpt-*</c>) is chat; an id that fits none is <c>other</c>. A gateway that serves other
/// names is still listed, as <c>other</c>.
/// </summary>
public static class OpenAIModelKinds
{
    /// <summary>Returns the kind of a model id: <c>embedding</c>, <c>image</c>, <c>video</c>, <c>transcription</c>, <c>speech</c>, <c>chat</c> or <c>other</c>, tested in that order on substrings of the id (case-insensitive).</summary>
    /// <param name="id">Model id as listed by the endpoint.</param>
    /// <returns>The kind.</returns>
    public static string Classify(string id)
    {
        bool Has(string marker) => id.Contains(marker, StringComparison.OrdinalIgnoreCase);

        if (Has("embedding"))
        {
            return PricingKinds.Embedding;
        }

        if (Has("dall-e") || Has("gpt-image") || Has("chatgpt-image"))
        {
            return "image";
        }

        if (Has("sora"))
        {
            return "video";
        }

        if (Has("transcribe") || Has("whisper"))
        {
            return "transcription";
        }

        if (Has("tts"))
        {
            return "speech";
        }

        var isTextFamily = id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase)
            || id.StartsWith("chatgpt-", StringComparison.OrdinalIgnoreCase)
            || (id.Length > 1 && (id[0] == 'o' || id[0] == 'O') && char.IsDigit(id[1]));
        return isTextFamily ? PricingKinds.Chat : "other";
    }
}

/// <summary>Reads <c>GET {base URL}/models</c> of an OpenAI-compatible endpoint, bounded in time and size.</summary>
internal static class OpenAIModelList
{
    private const long MaxBytes = 4 * 1024 * 1024;

    // The list says nothing about what a model reads, so only the families documented to read images are marked.
    private static bool ReadsImages(string id)
    {
        bool Starts(string prefix) => id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        bool Has(string marker) => id.Contains(marker, StringComparison.OrdinalIgnoreCase);
        return (Starts("gpt-4o") || Starts("gpt-4.1") || Starts("gpt-4-turbo") || Starts("gpt-5")
                || (Starts("o1") && !Starts("o1-mini")) || (Starts("o3") && !Starts("o3-mini")) || Starts("o4"))
            && !Has("audio") && !Has("realtime") && !Has("search");
    }

    public static async Task<IReadOnlyList<LariModelInfo>> ReadAsync(
        HttpClient http, string baseUrl, string apiKey, int timeoutSeconds, string? kind, IReadOnlyCollection<string> defaultKinds,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new LariException(Category(response.StatusCode), $"The model list answered {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    throw new LariException(LariErrorCategory.ProviderError, "The model list is larger than the allowed size.");
                }

                buffer.Write(chunk, 0, read);
            }

            return Parse(buffer.ToArray(), kind, defaultKinds);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, "The model list did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The model list could not be read.", ex);
        }
        catch (JsonException ex)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The model list is not valid JSON.", ex);
        }
    }

    internal static IReadOnlyList<LariModelInfo> Parse(byte[] json, string? kind, IReadOnlyCollection<string> defaultKinds)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var models = new List<LariModelInfo>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                continue;
            }

            var id = idElement.GetString()!;
            var modelKind = OpenAIModelKinds.Classify(id);
            if (kind is null ? !defaultKinds.Contains(modelKind) : modelKind != kind)
            {
                continue;
            }

            var owner = item.TryGetProperty("owned_by", out var ownedBy) && ownedBy.ValueKind == JsonValueKind.String ? ownedBy.GetString() : null;
            models.Add(new LariModelInfo(id, id, owner is null ? null : $"Owned by {owner}.", Kind: modelKind,
                Capabilities: modelKind == PricingKinds.Chat && ReadsImages(id)
                    ? new Dictionary<string, bool> { ["image_input"] = true }
                    : null));
        }

        return models.DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => model.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static LariErrorCategory Category(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => LariErrorCategory.Unauthorized,
        HttpStatusCode.TooManyRequests => LariErrorCategory.RateLimited,
        _ => LariErrorCategory.ProviderError
    };
}

/// <summary>
/// The model list of the <c>openai-media</c> module (<c>GET /models</c> with the tenant's key and base URL, under the same
/// host policy as the image client). Without a kind it lists the image and video models; ask for <c>chat</c>,
/// <c>embedding</c>, <c>speech</c> or <c>transcription</c> to see the others.
/// </summary>
public sealed class OpenAIMediaModelCatalog(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAIOptions>? hostOptions = null,
    IOptions<OpenAIImageHostPolicy>? hostPolicy = null) : IMediaModelCatalog
{
    private static readonly string[] DefaultKinds = ["image", "video"];

    /// <summary>Module name served by this catalog: <c>openai-media</c>.</summary>
    public string ModuleName => "openai-media";

    /// <inheritdoc/>
    /// <remarks>An invalid module configuration is reported as <see cref="Lari.AI.Core.Shared.Errors.LariException"/> (invalid request); list failures are thrown as <see cref="Lari.AI.Core.Shared.Errors.LariException"/> too. The call is bounded by the module timeout and 4 MiB.</remarks>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
    {
        OpenAIOptions options;
        try
        {
            options = OpenAIImageGenerationClientFactory.BuildOptions(config, hostOptions?.Value, hostPolicy?.Value);
        }
        catch (ArgumentException ex)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The OpenAI media module is not configured.", ex);
        }

        return await OpenAIModelList.ReadAsync(
            httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.ImageHttpClientName),
            options.BaseUrl, options.ApiKey, options.TimeoutSeconds, kind, DefaultKinds, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The model list of the <c>openai-speech</c> module (<c>GET /models</c> of the configured OpenAI-compatible endpoint). Without a
/// kind it lists the speech models; a gateway that names its models differently can be listed with <c>kind=other</c>.
/// </summary>
public sealed class OpenAISpeechModelCatalog(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAISpeechHostPolicy>? hostPolicy = null) : IMediaModelCatalog
{
    private static readonly string[] DefaultKinds = ["speech"];

    /// <summary>Module name served by this catalog: <c>openai-speech</c>.</summary>
    public string ModuleName => OpenAISpeechOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>An invalid module configuration is reported as <see cref="Lari.AI.Core.Shared.Errors.LariException"/> (invalid request); list failures are thrown as <see cref="Lari.AI.Core.Shared.Errors.LariException"/> too. The call is bounded by the module timeout and 4 MiB.</remarks>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
    {
        OpenAISpeechOptions options;
        try
        {
            options = OpenAISpeechSynthesisClientFactory.BuildOptions(config, hostPolicy?.Value);
        }
        catch (ArgumentException ex)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The OpenAI speech module is not configured.", ex);
        }

        return await OpenAIModelList.ReadAsync(
            httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.SpeechHttpClientName),
            options.BaseUrl, options.ApiKey, options.TimeoutSeconds, kind, DefaultKinds, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The model list of the <c>openai-transcription</c> module (<c>GET /models</c> of the configured OpenAI-compatible endpoint). Without a
/// kind it lists the transcription models.
/// </summary>
public sealed class OpenAITranscriptionModelCatalog(
    IHttpClientFactory httpClientFactory,
    IOptions<OpenAITranscriptionHostPolicy>? hostPolicy = null) : IMediaModelCatalog
{
    private static readonly string[] DefaultKinds = ["transcription"];

    /// <summary>Module name served by this catalog: <c>openai-transcription</c>.</summary>
    public string ModuleName => OpenAITranscriptionOptions.ModuleName;

    /// <inheritdoc/>
    /// <remarks>An invalid module configuration is reported as <see cref="LariException"/> (invalid request); list failures are thrown as <see cref="LariException"/> too. The call is bounded by the module timeout and 4 MiB.</remarks>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IReadOnlyDictionary<string, string> config, string? kind, CancellationToken cancellationToken = default)
    {
        OpenAITranscriptionOptions options;
        try
        {
            options = OpenAITranscriptionClientFactory.BuildOptions(config, hostPolicy?.Value);
        }
        catch (ArgumentException ex)
        {
            throw new LariException(LariErrorCategory.InvalidRequest, "The OpenAI transcription module is not configured.", ex);
        }

        return await OpenAIModelList.ReadAsync(
            httpClientFactory.CreateClient(OpenAIMediaServiceExtensions.TranscriptionHttpClientName),
            options.BaseUrl, options.ApiKey, options.TimeoutSeconds, kind, DefaultKinds, cancellationToken).ConfigureAwait(false);
    }
}
