using System.Globalization;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Transport;

namespace Lari.AI.Providers.Pollinations.Models;

/// <summary>
/// Pollinations model discovery. The capability-specific endpoints are
/// intentionally merged by model id so callers do not need a hardcoded model
/// list or name-based image/video checks.
/// </summary>
public sealed class PollinationsModelCatalog : ILariKindModelProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly PollinationsOptions _options;
    private readonly bool _ownsHttpClient;

    /// <summary>Creates the catalog and configures the HTTP client with the base address and the optional bearer key.</summary>
    /// <param name="options">Endpoint and timeout. Must not be <see langword="null"/>.</param>
    /// <param name="httpClient">Client to use. When <see langword="null"/> the catalog creates its own client and disposes it in <see cref="Dispose"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public PollinationsModelCatalog(PollinationsOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? PollinationsTransport.CreateFallbackClient();
        PollinationsTransport.ConfigureHttpClient(_httpClient, options);
    }

    /// <summary>The chat models (the list the agent editor and the module's model field use).</summary>
    public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
        => ListModelsAsync("chat", cancellationToken);

    /// <summary>The models of one kind (<c>chat</c>, <c>image</c>, <c>video</c>, <c>speech</c>, <c>music</c>, <c>transcription</c>, <c>embedding</c>).</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
        => (await GetModelsAsync(cancellationToken).ConfigureAwait(false))
            .Where(model => model.Kinds().Contains(kind, StringComparer.Ordinal))
            .Select(model => model.ToLariModelInfo(kind))
            .ToArray();

    /// <summary>
    /// Reads <c>v1/models</c>, <c>models</c>, <c>image/models</c>, <c>text/models</c>, <c>audio/models</c> and <c>embeddings/models</c> and merges the entries by
    /// model id (case-insensitive), ordered by id. Only <c>v1/models</c> is required: its failure throws <see cref="Exceptions.PollinationsException"/>,
    /// while a failed status, or a body that is not valid JSON, on the other endpoints is ignored. Each endpoint is read with retry on transient failures. Nothing is cached; every call queries the service.
    /// </summary>
    public async Task<IReadOnlyList<PollinationsModel>> GetModelsAsync(
        CancellationToken cancellationToken = default)
    {
        var endpoints = new (string Path, PollinationsModelCapability Capability, bool Required)[]
        {
            ("v1/models", PollinationsModelCapability.None, true),
            ("models", PollinationsModelCapability.None, false),
            ("image/models", PollinationsModelCapability.None, false),
            ("text/models", PollinationsModelCapability.Text, false),
            ("audio/models", PollinationsModelCapability.AudioGeneration, false),
            ("embeddings/models", PollinationsModelCapability.Embeddings, false)
        };

        var merged = new Dictionary<string, PollinationsModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in endpoints)
        {
            foreach (var model in await ReadEndpointAsync(endpoint.Path, endpoint.Capability, endpoint.Required, cancellationToken).ConfigureAwait(false))
            {
                if (!merged.TryGetValue(model.Id, out var existing))
                {
                    merged[model.Id] = model;
                    continue;
                }

                merged[model.Id] = existing with
                {
                    Name = string.IsNullOrWhiteSpace(existing.Name) ? model.Name : existing.Name,
                    Provider = existing.Provider ?? model.Provider,
                    Capabilities = existing.Capabilities | model.Capabilities,
                    SupportedEndpoints = (existing.SupportedEndpoints ?? [])
                        .Concat(model.SupportedEndpoints ?? [])
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    PricePer1MInput = existing.PricePer1MInput ?? model.PricePer1MInput,
                    PricePer1MOutput = existing.PricePer1MOutput ?? model.PricePer1MOutput
                };
            }
        }

        return merged.Values.OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Returns the models that declare every capability flag in <paramref name="capability"/>.</summary>
    /// <param name="capability">Capability flags that must all be present.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<IReadOnlyList<PollinationsModel>> GetModelsAsync(
        PollinationsModelCapability capability,
        CancellationToken cancellationToken = default)
        => (await GetModelsAsync(cancellationToken).ConfigureAwait(false))
            .Where(model => (model.Capabilities & capability) == capability)
            .ToArray();

    /// <summary>Disposes the underlying <see cref="HttpClient"/> only when the catalog created it.</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<IReadOnlyList<PollinationsModel>> ReadEndpointAsync(
        string path,
        PollinationsModelCapability endpointCapability,
        bool required,
        CancellationToken cancellationToken)
    {
        using var timeout = PollinationsTransport.CreateTimeoutToken(cancellationToken, _options.TextTimeoutSeconds);
        using var response = await PollinationsTransport.SendWithRetryAsync(
            _httpClient,
            () => new HttpRequestMessage(HttpMethod.Get, path),
            _options,
            timeout.Token,
            retryTransient: true).ConfigureAwait(false); // Discovery is an idempotent GET.

        if (!response.IsSuccessStatusCode)
        {
            var exception = await PollinationsTransport.CreateExceptionAsync(response, $"model discovery at '{path}'", timeout.Token).ConfigureAwait(false);
            if (required)
            {
                throw exception;
            }

            return [];
        }

        var payload = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            return ParseModels(payload, path, endpointCapability);
        }
        catch (JsonException) when (!required)
        {
            // An optional endpoint that answers with a body that is not valid JSON is skipped, like one that answers with an error status.
            return [];
        }
    }

    private static IReadOnlyList<PollinationsModel> ParseModels(
        string payload,
        string endpoint,
        PollinationsModelCapability endpointCapability)
    {
        using var document = JsonDocument.Parse(payload);
        var items = EnumerateItems(document.RootElement).ToArray();
        var models = new List<PollinationsModel>(items.Length);

        foreach (var item in items)
        {
            var id = GetString(item, "id", "model", "name");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var capabilities = endpointCapability | ParseCapabilities(item, endpoint);
            var endpoints = GetStringArray(item, "supported_endpoints", "endpoints");
            models.Add(new PollinationsModel(
                id,
                GetString(item, "display_name", "name", "id") ?? id,
                GetString(item, "provider", "owned_by", "owner"),
                capabilities,
                endpoints,
                GetPrice(item, "input", "prompt", "input_price"),
                GetPrice(item, "output", "completion", "output_price")));
        }

        return models;
    }

    private static IEnumerable<JsonElement> EnumerateItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                yield return item;
            }

            yield break;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var propertyName in new[] { "data", "models", "items", "results" })
        {
            if (root.TryGetProperty(propertyName, out var collection))
            {
                foreach (var item in EnumerateItems(collection))
                {
                    yield return item;
                }

                yield break;
            }
        }

        yield return root;
    }

    private static PollinationsModelCapability ParseCapabilities(JsonElement item, string endpoint)
    {
        var capabilities = PollinationsModelCapability.None;
        foreach (var value in GetStringArray(item, "capabilities", "input_modalities", "output_modalities", "modalities", "supported_endpoints"))
        {
            var normalized = value.ToLowerInvariant();
            if (normalized.Contains("text") || normalized.Contains("chat") || normalized.Contains("completion")) capabilities |= PollinationsModelCapability.Text;
            if (normalized.Contains("vision") || normalized.Contains("image_input")) capabilities |= PollinationsModelCapability.Vision;
            if (normalized.Contains("image")) capabilities |= normalized.Contains("edit") ? PollinationsModelCapability.ImageEditing : PollinationsModelCapability.ImageGeneration;
            if (normalized.Contains("image-to-video") || normalized.Contains("image_to_video")) capabilities |= PollinationsModelCapability.ImageToVideo | PollinationsModelCapability.VideoGeneration;
            else if (normalized.Contains("video")) capabilities |= PollinationsModelCapability.VideoGeneration;
            if (normalized.Contains("audio")) capabilities |= PollinationsModelCapability.AudioGeneration;
            if (normalized.Contains("speech")) capabilities |= PollinationsModelCapability.TextToSpeech;
            if (normalized.Contains("embedding")) capabilities |= PollinationsModelCapability.Embeddings;
            if (normalized.Contains("tool")) capabilities |= PollinationsModelCapability.Tools;
            if (normalized.Contains("stream")) capabilities |= PollinationsModelCapability.Streaming;
        }

        foreach (var property in new[] { "tools", "supports_tools" })
        {
            if (item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True)
            {
                capabilities |= PollinationsModelCapability.Tools;
            }
        }

        if (item.TryGetProperty("reasoning", out var reasoning) && reasoning.ValueKind == JsonValueKind.True)
        {
            capabilities |= PollinationsModelCapability.Text;
        }

        if (endpoint.Contains("image", StringComparison.OrdinalIgnoreCase))
        {
            capabilities |= PollinationsModelCapability.ImageGeneration;
            if (GetStringArray(item, "video_capabilities", "videoCapabilities").Count > 0
                || HasNonEmptyProperty(item, "video_capabilities", "videoCapabilities"))
            {
                capabilities |= PollinationsModelCapability.ImageToVideo | PollinationsModelCapability.VideoGeneration;
            }
        }

        if (endpoint.Contains("audio", StringComparison.OrdinalIgnoreCase))
        {
            capabilities |= PollinationsModelCapability.AudioGeneration;
        }

        return capabilities;
    }

    private static bool HasNonEmptyProperty(JsonElement item, params string[] propertyNames)
        => propertyNames.Any(propertyName => item.TryGetProperty(propertyName, out var property)
            && property.ValueKind is JsonValueKind.Array or JsonValueKind.Object
            && (property.ValueKind == JsonValueKind.Array
                ? property.EnumerateArray().Any()
                : property.EnumerateObject().Any()));

    private static IReadOnlyList<string> GetStringArray(JsonElement item, params string[] propertyNames)
    {
        var values = new List<string>();
        foreach (var propertyName in propertyNames)
        {
            if (!item.TryGetProperty(propertyName, out var property))
            {
                continue;
            }

            if (property.ValueKind == JsonValueKind.Array)
            {
                values.AddRange(property.EnumerateArray()
                    .Where(element => element.ValueKind == JsonValueKind.String)
                    .Select(element => element.GetString())
                    .Where(value => !string.IsNullOrWhiteSpace(value))!);
            }
            else if (property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString()))
            {
                values.Add(property.GetString()!);
            }
        }

        return values.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? GetString(JsonElement item, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (item.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static decimal? GetPrice(JsonElement item, params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
        {
            if (item.TryGetProperty(propertyName, out var direct) && TryParseDecimal(direct, out var value))
            {
                return value;
            }
        }

        if (item.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object)
        {
            foreach (var propertyName in propertyNames)
            {
                if (pricing.TryGetProperty(propertyName, out var nested) && TryParseDecimal(nested, out var value))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static bool TryParseDecimal(JsonElement value, out decimal result)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out result))
        {
            return true;
        }

        result = 0;
        return value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out result);
    }
}
