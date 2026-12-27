using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Google.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Google.Media;

/// <summary>Creates <see cref="GoogleVeoGenerationClient"/> instances for the <c>google-media</c> module from per-tenant configuration.</summary>
/// <param name="httpClientFactory">Source of the named <c>lari-google-media</c> HTTP client (redirects disabled).</param>
/// <param name="hostPolicy">Operator host list that a tenant <c>BaseUrl</c> must satisfy; the default (<c>googleapis.com</c>) is used when <see langword="null"/>.</param>
public sealed class GoogleVeoGenerationClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<GoogleMediaHostPolicy>? hostPolicy = null) : IVideoGenerationClientFactory
{
    /// <summary>Module name served by this factory: <c>google-media</c>.</summary>
    public string ModuleName => "google-media";

    /// <inheritdoc/>
    /// <remarks>Builds the options like the Imagen factory: <c>ProjectId</c> is required and the <c>BaseUrl</c> is checked against the operator host list.</remarks>
    public IVideoGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = GoogleImagenGenerationClientFactory.BuildOptions(config, hostPolicy?.Value);
        var tokens = GoogleImagenGenerationClientFactory.Tokens(config, hostPolicy?.Value);
        return new GoogleVeoGenerationClient(
            options,
            httpClientFactory.CreateClient(GoogleMediaHostPolicy.HttpClientName),
            tokens);
    }
}
