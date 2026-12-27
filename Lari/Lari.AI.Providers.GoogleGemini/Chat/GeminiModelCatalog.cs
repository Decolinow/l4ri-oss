using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Wire;

namespace Lari.AI.Providers.GoogleGemini.Chat;

/// <summary>One entry of <c>GET /v1beta/models</c>, reduced to what the catalog uses.</summary>
internal sealed record GeminiCatalogModel(
    string Id, string DisplayName, string? Description, long? InputTokenLimit, IReadOnlyList<string> Methods, bool? Thinking);

/// <summary>
/// Per-credential cache of the model list. The key is a SHA-256 of base URL and API key, so the key itself is never
/// stored. A failed refresh is remembered for a minute so a broken key is not retried on every page open.
/// </summary>
public sealed class GeminiModelCatalogCache(TimeProvider? timeProvider = null)
{
    internal static readonly TimeSpan FailureMemory = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<GeminiCatalogModel> Models)> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset At, GeminiException Error)> _failures = new(StringComparer.Ordinal);

    internal static string KeyFor(string baseUrl, string apiKey)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseUrl + "|" + apiKey)));

    internal IReadOnlyList<GeminiCatalogModel>? TryGet(string key, TimeSpan ttl)
    {
        lock (_gate)
        {
            return ttl > TimeSpan.Zero && _entries.TryGetValue(key, out var entry) && _time.GetUtcNow() - entry.At <= ttl
                ? entry.Models
                : null;
        }
    }

    internal void Store(string key, IReadOnlyList<GeminiCatalogModel> models)
    {
        lock (_gate)
        {
            _entries[key] = (_time.GetUtcNow(), models);
            _failures.Remove(key);
        }
    }

    internal void RecordFailure(string key, GeminiException error)
    {
        lock (_gate) _failures[key] = (_time.GetUtcNow(), error);
    }

    /// <summary>The failure remembered for this credential, or null when none is remembered (or it is older than <see cref="FailureMemory"/>).</summary>
    internal GeminiException? RecentFailure(string key)
    {
        lock (_gate) return _failures.TryGetValue(key, out var entry) && _time.GetUtcNow() - entry.At < FailureMemory ? entry.Error : null;
    }
}

/// <summary>
/// The model options of the module: <c>GET /v1beta/models</c> (paged), filtered to the models that support
/// <c>generateContent</c> (chat) or <c>embedContent</c> (embeddings), cached per credential. When the call fails for a
/// reason other than the credential, a static list of current ids is returned so the admin form still offers real choices.
/// </summary>
internal sealed class GeminiModelCatalog(GeminiOptions options, GeminiRequestSender sender, GeminiModelCatalogCache? cache = null)
{
    private const int PageSize = 1000;
    private const int MaxPages = 5;

    /// <summary>Current stable chat ids of Google's model page (read 2026-11-25), used only when the live list cannot be read.</summary>
    public static readonly IReadOnlyList<string> FallbackChatModels =
        ["gemini-3.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.6-flash", "gemini-3.8-flash"];

    public static readonly IReadOnlyList<string> FallbackEmbeddingModels = ["gemini-embedding-2", "gemini-embedding-001"];

    // Models that support generateContent but are not chat models: media generation, speech, live audio, robotics.
    private static readonly string[] NonChatMarkers =
        ["-image", "-tts", "live", "native-audio", "robotics", "computer-use", "omni", "veo", "imagen", "lyria", "embedding", "aqa"];

    public Task<IReadOnlyList<LariModelInfo>> ListChatModelsAsync(CancellationToken cancellationToken)
        => ListAsync("generateContent", id => !NonChatMarkers.Any(marker => id.Contains(marker, StringComparison.OrdinalIgnoreCase)),
            FallbackChatModels, cancellationToken);

    public Task<IReadOnlyList<LariModelInfo>> ListEmbeddingModelsAsync(CancellationToken cancellationToken)
        => ListAsync("embedContent", _ => true, FallbackEmbeddingModels, cancellationToken);

    /// <summary>
    /// Lists the models of one kind (<c>chat</c>, <c>embedding</c>, <c>image</c>, <c>video</c>, <c>speech</c>, <c>music</c>),
    /// or the media models (every kind except chat and embedding) when <paramref name="kind"/> is null. Chat and embedding keep their static fallback
    /// when the list cannot be read; the media kinds have none (the caller then falls back to the price list).
    /// </summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListByKindAsync(string? kind, CancellationToken cancellationToken)
    {
        if (kind == PricingKinds.Chat)
        {
            return await ListChatModelsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (kind == PricingKinds.Embedding)
        {
            return (await ListEmbeddingModelsAsync(cancellationToken).ConfigureAwait(false))
                .Select(info => info with { Kind = PricingKinds.Embedding })
                .ToList();
        }

        var models = await LoadAsync(cancellationToken).ConfigureAwait(false);
        return (models ?? [])
            .Select(model => (Model: model, Kind: ClassifyKind(model)))
            .Where(item => item.Kind is not null
                && (kind is null ? item.Kind is not (PricingKinds.Chat or PricingKinds.Embedding) : item.Kind == kind))
            .Select(item => ToInfo(item.Model) with { Kind = item.Kind! })
            .OrderBy(info => info.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The kind of a listed model from its id and supported methods, or null when it fits no kind the framework serves.</summary>
    internal static string? ClassifyKind(GeminiCatalogModel model)
    {
        var id = model.Id;
        bool Has(string marker) => id.Contains(marker, StringComparison.OrdinalIgnoreCase);
        bool Supports(string method) => model.Methods.Contains(method, StringComparer.OrdinalIgnoreCase);

        if (Supports("embedContent") || Supports("embedText") || Has("embedding"))
        {
            return PricingKinds.Embedding;
        }

        if (Has("veo") || Has("omni") || Supports("predictLongRunning"))
        {
            return "video";
        }

        if (Has("imagen") || Has("-image") || Supports("predict"))
        {
            return "image";
        }

        if (Has("lyria"))
        {
            return "music";
        }

        if (Has("-tts"))
        {
            return "speech";
        }

        return Supports("generateContent") && !NonChatMarkers.Any(Has) ? PricingKinds.Chat : null;
    }

    private async Task<IReadOnlyList<LariModelInfo>> ListAsync(
        string method, Func<string, bool> accept, IReadOnlyList<string> fallback, CancellationToken cancellationToken)
    {
        var models = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (models is null)
        {
            return Fallback(fallback);
        }

        var listed = models
            .Where(model => model.Methods.Contains(method, StringComparer.OrdinalIgnoreCase) && accept(model.Id))
            .Select(ToInfo)
            .OrderBy(info => info.Id, StringComparer.Ordinal)
            .ToList();
        return listed.Count > 0 ? listed : Fallback(fallback);
    }

    /// <summary>
    /// The cached or freshly read model list. Null when the list could not be read for a reason other than the credential (the
    /// caller then uses a static list); a bad credential throws, so the admin console does not look healthy.
    /// </summary>
    private async Task<IReadOnlyList<GeminiCatalogModel>?> LoadAsync(CancellationToken cancellationToken)
    {
        var key = GeminiModelCatalogCache.KeyFor(options.BaseUrl, options.ApiKey);
        var ttl = TimeSpan.FromMinutes(options.ModelCatalogCacheMinutes);
        var models = cache?.TryGet(key, ttl);
        if (models is null)
        {
            if (cache?.RecentFailure(key) is { } remembered)
            {
                // A bad credential keeps failing for as long as it is remembered: a static list would make the admin UI look healthy.
                if (remembered.Category == GeminiErrorCategory.Unauthorized)
                {
                    throw GeminiChatErrors.ToLari(remembered);
                }

                return null;
            }

            try
            {
                models = await FetchAsync(cancellationToken).ConfigureAwait(false);
                cache?.Store(key, models);
            }
            catch (GeminiException error) when (error.Category == GeminiErrorCategory.Unauthorized)
            {
                cache?.RecordFailure(key, error);
                throw GeminiChatErrors.ToLari(error);
            }
            catch (GeminiException error)
            {
                cache?.RecordFailure(key, error);
                return null;
            }
        }

        return models;
    }

    private static IReadOnlyList<LariModelInfo> Fallback(IReadOnlyList<string> ids)
        => ids.Select(id => new LariModelInfo(
            id, id, Description: "Static list: the model list of the Gemini API could not be read.", Capabilities: ImageInputOf(id))).ToList();

    // Every Gemini generation model reads images; the list does not say so, and says nothing about the other families.
    private static IReadOnlyDictionary<string, bool>? ImageInputOf(string id)
        => id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase) && !id.Contains("embedding", StringComparison.OrdinalIgnoreCase)
            ? new Dictionary<string, bool> { ["image_input"] = true }
            : null;

    private static LariModelInfo ToInfo(GeminiCatalogModel model)
        => new(model.Id, string.IsNullOrWhiteSpace(model.DisplayName) ? model.Id : model.DisplayName, model.Description,
            model.InputTokenLimit,
            Capabilities: CapabilitiesOf(model));

    private static IReadOnlyDictionary<string, bool>? CapabilitiesOf(GeminiCatalogModel model)
    {
        var capabilities = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (model.Thinking is { } thinking)
        {
            capabilities["reasoning"] = thinking;
        }

        if (ImageInputOf(model.Id) is not null)
        {
            capabilities["image_input"] = true;
        }

        return capabilities.Count > 0 ? capabilities : null;
    }

    private async Task<IReadOnlyList<GeminiCatalogModel>> FetchAsync(CancellationToken cancellationToken)
    {
        var models = new List<GeminiCatalogModel>();
        string? token = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var path = $"/v1beta/models?pageSize={PageSize}" + (token is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(token)}");
            var response = await sender.SendAsync(
                () => sender.Create(HttpMethod.Get, path), options.ChatTimeoutSeconds, options.MaxResponseBytes, cancellationToken)
                .ConfigureAwait(false);
            using var document = GeminiJson.Parse(response.Body);
            foreach (var item in GeminiJson.Items(document.RootElement, "models"))
            {
                var name = GeminiJson.Str(item, "baseModelId") ?? GeminiJson.Str(item, "name");
                if (name is null)
                {
                    continue;
                }

                var id = name.StartsWith("models/", StringComparison.Ordinal) ? name["models/".Length..] : name;
                models.Add(new GeminiCatalogModel(
                    id,
                    GeminiJson.Str(item, "displayName") ?? id,
                    GeminiJson.Str(item, "description"),
                    GeminiJson.Long(item, "inputTokenLimit"),
                    GeminiJson.Items(item, "supportedGenerationMethods").Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!).ToList(),
                    GeminiJson.Prop(item, "thinking") is { } thinking && thinking.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? thinking.GetBoolean()
                        : null));
            }

            token = GeminiJson.Str(document.RootElement, "nextPageToken");
            if (string.IsNullOrEmpty(token))
            {
                return models;
            }
        }

        return models;
    }
}
