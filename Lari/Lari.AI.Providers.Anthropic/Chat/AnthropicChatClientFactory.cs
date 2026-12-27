using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Lari.AI.Core.Providers.Domain;

namespace Lari.AI.Providers.Anthropic.Chat;

/// <summary>
/// Creates <see cref="AnthropicChatClient"/> instances for the <c>anthropic</c> module from the module parameters, under the operator host policy.
/// </summary>
/// <param name="httpClientFactory">Source of the named HTTP client <see cref="HttpClientName"/>.</param>
/// <param name="catalogCache">Shared model-list cache; passed to the client for model-list and capability lookups.</param>
/// <param name="loggerFactory">Logger source; null disables logging.</param>
/// <param name="hostPolicy">Operator host policy for the base URL; null uses the defaults.</param>
/// <param name="configuration">Host configuration, read for the request-fingerprint logging switch; may be null.</param>
public sealed class AnthropicChatClientFactory(
    IHttpClientFactory httpClientFactory,
    AnthropicModelCatalogCache? catalogCache = null,
    ILoggerFactory? loggerFactory = null,
    IOptions<AnthropicHostPolicy>? hostPolicy = null,
    Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : IChatClientFactory
{
    private static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];
    /// <summary>Name of the named HTTP client used for calls: <c>lari-anthropic</c>.</summary>
    public const string HttpClientName = "lari-anthropic";
    /// <summary>Module name served by this factory: <c>anthropic</c>.</summary>
    public string ModuleName => "anthropic";

    /// <inheritdoc/>
    /// <remarks>Throws <see cref="ArgumentException"/> for another module name or a base URL outside the host policy, and a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when <c>ApiKey</c> or <c>Model</c> is missing or blank. Invalid numeric parameters are logged and replaced by their defaults.</remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        if (!string.Equals(moduleName, ModuleName, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Unsupported provider.", nameof(moduleName));

        var logger = loggerFactory?.CreateLogger("Lari.AI.Providers.Anthropic");
        var maxOutputTokens = AnthropicOptions.DefaultMaxOutputTokens;
        if (config.TryGetValue("MaxOutputTokens", out var maxText) && !string.IsNullOrWhiteSpace(maxText))
        {
            if (int.TryParse(maxText, out var parsedMax) && parsedMax >= 0) maxOutputTokens = parsedMax;
            else logger?.LogWarning("Anthropic module parameter MaxOutputTokens is not a non-negative integer; using {Default} (0 is the model's maximum).", maxOutputTokens);
        }
        int Bounded(string name, int fallback, int min, int max)
        {
            if (!config.TryGetValue(name, out var text) || string.IsNullOrWhiteSpace(text)) return fallback;
            if (int.TryParse(text, out var value) && value >= min && value <= max) return value;
            logger?.LogWarning("Anthropic module parameter {Parameter} must be an integer between {Min} and {Max}; using {Default}.", name, min, max, fallback);
            return fallback;
        }
        bool Flag(string name) => config.TryGetValue(name, out var text) && bool.TryParse(text, out var on) && on;
        string Required(string name)
            => config.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new LariException(LariErrorCategory.InvalidRequest, $"The Anthropic module requires the '{name}' parameter.");
        var defaultEffort = string.Empty;
        if (config.TryGetValue("DefaultEffort", out var effortText) && !string.IsNullOrWhiteSpace(effortText))
        {
            if (Efforts.Contains(effortText.Trim(), StringComparer.OrdinalIgnoreCase)) defaultEffort = effortText.Trim().ToLowerInvariant();
            else logger?.LogWarning("Anthropic module parameter DefaultEffort must be one of low, medium, high, xhigh or max; ignoring it.");
        }

        var options = new AnthropicOptions
        {
            MaxOutputTokens = maxOutputTokens,
            CacheTtl = config.TryGetValue("CacheTtl", out var ttlText) && string.Equals(ttlText?.Trim(), "1h", StringComparison.OrdinalIgnoreCase)
                ? AnthropicCacheTtl.OneHour : AnthropicCacheTtl.FiveMinutes,
            CacheMode = config.TryGetValue("CacheMode", out var modeText)
                && Enum.TryParse<AnthropicCacheMode>(modeText?.Trim(), ignoreCase: true, out var cacheMode)
                    ? cacheMode : AnthropicCacheMode.Automatic,
            CacheControlSupported = !(config.TryGetValue("CacheControlSupported", out var supportedText)
                && bool.TryParse(supportedText, out var supported) && !supported),
            ServerSideFallback = Flag("ServerSideFallback"),
            StrictTools = Flag("StrictTools"),
            MidConversationToolChanges = Flag("MidConversationToolChanges"),
            EagerToolInputStreaming = Flag("EagerToolInputStreaming"),
            CodeExecution = Flag("CodeExecution"),
            CacheTools = config.TryGetValue("CacheTools", out var toolsText) && bool.TryParse(toolsText, out var cacheTools) && cacheTools,
            StreamIdleTimeoutSeconds = Bounded("StreamIdleTimeoutSeconds", 120, 0, 3600),
            MaxRetries = Bounded("MaxRetries", 2, 0, 5),
            RetryBaseDelayMs = Bounded("RetryBaseDelayMs", 1000, 0, 600_000),
            RetryMaxDelayMs = Bounded("RetryMaxDelayMs", 30_000, 0, 600_000),
            MaxRetryAfterSeconds = Bounded("MaxRetryAfterSeconds", 60, 0, 3600),
            ForcedToolChoicePolicy = config.TryGetValue("ForcedToolChoicePolicy", out var policyText)
                && Enum.TryParse<AnthropicForcedToolChoicePolicy>(policyText?.Trim(), ignoreCase: true, out var policy)
                    ? policy : AnthropicForcedToolChoicePolicy.Fail,
            DefaultEffort = defaultEffort,
            ExactTokenCounting = config.TryGetValue("ExactTokenCounting", out var exactText) && bool.TryParse(exactText, out var exact) && exact,
            CodeExecutionContainerCostUsd = config.TryGetValue("CodeExecutionContainerCostUsd", out var containerText)
                && decimal.TryParse(containerText, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var containerCost)
                && containerCost is > 0 and <= 100
                    ? containerCost : 0m,
            ApiKey = Required("ApiKey"),
            Model = Required("Model"),
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) && !string.IsNullOrWhiteSpace(baseUrl)
                ? baseUrl : AnthropicOptions.DefaultBaseUrl,
            ApiVersion = config.TryGetValue("ApiVersion", out var apiVersion) && !string.IsNullOrWhiteSpace(apiVersion)
                ? apiVersion : AnthropicOptions.DefaultApiVersion,
            WorkspaceId = config.TryGetValue("WorkspaceId", out var workspaceId) && !string.IsNullOrWhiteSpace(workspaceId)
                ? workspaceId : null,
            LogRequestFingerprints = bool.TryParse(configuration?[AnthropicRequestFingerprint.ConfigurationKey], out var fingerprints) && fingerprints,
            // On unless switched off: a conversation resends its whole history every turn.
            PromptCaching = !(config.TryGetValue("PromptCaching", out var caching)
                && bool.TryParse(caching, out var enabled) && !enabled),
            ThinkingBudgetTokens = config.TryGetValue("ThinkingBudgetTokens", out var thinking)
                && int.TryParse(thinking, out var budget) && budget > 0 ? budget : null,
            IncludeDeprecatedModels = config.TryGetValue("IncludeDeprecatedModels", out var deprecated)
                && bool.TryParse(deprecated, out var includeDeprecated) && includeDeprecated,
            ModelCatalogCacheMinutes = config.TryGetValue("ModelCatalogCacheMinutes", out var cacheMinutes)
                && int.TryParse(cacheMinutes, out var minutes) && minutes >= 0 ? minutes : 10
        };
        ValidateBaseUrl(options, hostPolicy?.Value ?? new AnthropicHostPolicy());
        var httpClient = httpClientFactory.CreateClient(HttpClientName);
        try
        {
            return new AnthropicChatClient(options, httpClient, ownsClient: true, catalogCache, logger);
        }
        catch
        {
            httpClient.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The base URL must be an https URL on an operator-listed host (exact name or subdomain). An http URL is accepted
    /// only for a loopback host listed by its exact name when the operator sets AllowInsecureLoopback. A rejection throws
    /// ArgumentException naming the provider and host, never the API key.
    /// </summary>
    private static void ValidateBaseUrl(AnthropicOptions options, AnthropicHostPolicy policy)
    {
        var candidate = options.BaseUrl;
        if (policy.AllowInsecureLoopback
            && Uri.TryCreate(candidate, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttp
            && AnthropicChatClient.IsLoopbackHost(parsed))
        {
            candidate = new UriBuilder(parsed) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.ToString();
            options.AllowInsecureLoopback = true;
        }

        ProviderEndpointPolicy.Validate(candidate, policy.AllowedBaseHosts, "Anthropic");
    }
}
