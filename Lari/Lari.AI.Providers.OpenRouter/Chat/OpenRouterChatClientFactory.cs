using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.OpenRouter.Chat;

/// <summary>
/// Creates <see cref="OpenRouterChatClient"/> instances. Every client gets its
/// own <see cref="HttpClient"/> because the API key and site headers are
/// per-client state. The connection pool comes from the
/// <see cref="IHttpClientFactory"/> when one is supplied; otherwise every
/// client this factory creates shares one handler.
/// </summary>
public sealed class OpenRouterChatClientFactory(
    IHttpClientFactory? httpClientFactory = null,
    HttpMessageHandler? handler = null,
    IOptions<OpenRouterHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>
    /// Name of the <see cref="HttpClient"/> the factory resolves from <see cref="IHttpClientFactory"/>. It is the name
    /// <c>AddOpenRouter()</c> registers, so the handler configured there (no redirects) applies to tenant clients too.
    /// </summary>
    public const string HttpClientName = "lari-openrouter";

    private readonly HttpMessageHandler _handler = handler ?? OpenRouterChatClient.SharedHandler;

    /// <inheritdoc />
    public string ModuleName => "openrouter";

    /// <inheritdoc />
    /// <remarks>
    /// <c>ApiKey</c> and <c>Model</c> are read with the indexer, so a missing key throws <see cref="KeyNotFoundException"/>.
    /// <c>BaseUrl</c> defaults to <see cref="OpenRouterOptions.DefaultBaseUrl"/> and must be an https URL on a host of
    /// <see cref="OpenRouterHostPolicy.AllowedBaseHosts"/> (otherwise <see cref="ArgumentException"/>); <c>TimeoutSeconds</c> defaults
    /// to 600 and its range is checked by the client; <c>SiteName</c> and <c>SiteUrl</c> are optional attribution headers.
    /// </remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = new OpenRouterOptions
        {
            ApiKey = config["ApiKey"],
            Model = config["Model"],
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) ? baseUrl : OpenRouterOptions.DefaultBaseUrl,
            TimeoutSeconds = config.TryGetValue("TimeoutSeconds", out var timeoutSeconds)
                && int.TryParse(timeoutSeconds, out var parsedTimeoutSeconds)
                    ? parsedTimeoutSeconds
                    : 600,
            SiteName = config.TryGetValue("SiteName", out var siteName) ? siteName : null,
            SiteUrl = config.TryGetValue("SiteUrl", out var siteUrl) ? siteUrl : null
        };

        ProviderEndpointPolicy.Validate(
            options.BaseUrl, (hostPolicy?.Value ?? new OpenRouterHostPolicy()).AllowedBaseHosts, "OpenRouter");

        var httpClient = httpClientFactory?.CreateClient(HttpClientName)
            ?? new HttpClient(_handler, disposeHandler: false);
        return new OpenRouterChatClient(options, httpClient);
    }
}
