using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.Pollinations.Chat;

/// <summary>Creates <see cref="PollinationsChatClient"/> instances for the <c>pollinations</c> module from per-tenant configuration.</summary>
/// <param name="httpClientFactory">Source of the named <c>lari-pollinations</c> HTTP client (redirects disabled).</param>
/// <param name="hostPolicy">Operator host list that a tenant <c>BaseUrl</c> must satisfy; the default list is used when <see langword="null"/>.</param>
public sealed class PollinationsChatClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<PollinationsHostPolicy>? hostPolicy = null) : IChatClientFactory
{
    /// <summary>Module name served by this factory: <c>pollinations</c>.</summary>
    public string ModuleName => "pollinations";

    /// <inheritdoc/>
    /// <remarks>Missing or non-positive numeric settings fall back to the option defaults; a <c>BaseUrl</c> outside the operator host list is rejected before the client is created.</remarks>
    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = PollinationsOptionsFactory.FromConfig(config, hostPolicy?.Value);
        return new PollinationsChatClient(options, httpClientFactory.CreateClient("lari-pollinations"));
    }
}
