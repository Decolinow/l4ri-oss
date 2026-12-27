using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.ZAI.Chat;

/// <summary>
/// Creates <see cref="ZAIChatClient"/> instances. Every client gets its own
/// <see cref="HttpClient"/> because the API key is per-client state. The
/// connection pool comes from the <see cref="IHttpClientFactory"/> when one is
/// supplied; otherwise every client this factory creates shares one handler.
/// </summary>
public sealed class ZAIChatClientFactory(
    IHttpClientFactory? httpClientFactory = null,
    HttpMessageHandler? handler = null,
    IOptions<ZAIHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>
    /// Name of the <see cref="HttpClient"/> the factory resolves from <see cref="IHttpClientFactory"/>. It is the name
    /// <c>AddZAI()</c> registers, so the handler configured there (no redirects) applies to tenant clients too.
    /// </summary>
    public const string HttpClientName = "lari-zai";

    private readonly HttpMessageHandler _handler = handler ?? ZAIChatClient.SharedHandler;

    /// <inheritdoc />
    public string ModuleName => "zai";

    /// <inheritdoc />
    /// <remarks>
    /// <c>ApiKey</c> and <c>Model</c> are read with the indexer, so a missing key throws <see cref="KeyNotFoundException"/>.
    /// <c>BaseUrl</c> defaults to <see cref="ZAIOptions.DefaultBaseUrl"/> and must be an https URL on a host of
    /// <see cref="ZAIHostPolicy.AllowedBaseHosts"/>, otherwise <see cref="ArgumentException"/> is thrown.
    /// </remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = new ZAIOptions
        {
            ApiKey = config["ApiKey"],
            Model = config["Model"],
            BaseUrl = config.TryGetValue("BaseUrl", out var baseUrl) ? baseUrl : ZAIOptions.DefaultBaseUrl
        };
        if (config.TryGetValue("StreamIdleTimeoutSeconds", out var idle)
            && int.TryParse(idle, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds <= 3600)
        {
            options.StreamIdleTimeoutSeconds = seconds;
        }

        ProviderEndpointPolicy.Validate(
            options.BaseUrl, (hostPolicy?.Value ?? new ZAIHostPolicy()).AllowedBaseHosts, "Z.AI");

        var httpClient = httpClientFactory?.CreateClient(HttpClientName)
            ?? new HttpClient(_handler, disposeHandler: false);
        return new ZAIChatClient(options, httpClient);
    }
}
