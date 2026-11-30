using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.Pollinations.Media;

/// <summary>Creates <see cref="PollinationsSpeechSynthesisClient"/> instances for the <c>pollinations</c> module from per-tenant configuration.</summary>
/// <param name="httpClientFactory">Source of the named <c>lari-pollinations</c> HTTP client (redirects disabled).</param>
/// <param name="hostPolicy">Operator host list that a tenant <c>BaseUrl</c> must satisfy; the default list is used when <see langword="null"/>.</param>
public sealed class PollinationsSpeechSynthesisClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<PollinationsHostPolicy>? hostPolicy = null) : ISpeechSynthesisClientFactory
{
    /// <summary>Module name served by this factory: <c>pollinations</c>.</summary>
    public string ModuleName => "pollinations";

    /// <inheritdoc/>
    /// <remarks>A <c>BaseUrl</c> outside the operator host list is rejected before the client is created.</remarks>
    public ISpeechSynthesisClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new PollinationsSpeechSynthesisClient(
            PollinationsOptionsFactory.FromConfig(config, hostPolicy?.Value),
            httpClientFactory.CreateClient("lari-pollinations"));
}
