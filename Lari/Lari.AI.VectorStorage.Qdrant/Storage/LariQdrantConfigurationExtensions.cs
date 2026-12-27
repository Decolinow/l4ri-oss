using System.Globalization;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.VectorStorage.Qdrant.Storage;

/// <summary>
/// Opt-in registration of the Qdrant vector storage module from host configuration. The module is registered only when the
/// operator supplies an endpoint (<c>Modules:qdrant:Host</c> or <c>ConnectionStrings:Qdrant</c>), and the configuration is validated at registration so a
/// misspelled value fails the start instead of the first retrieval call. Messages name configuration keys and never carry a
/// credential. Because the values live under <c>Modules:qdrant:*</c>, they also pin the endpoint against tenant overrides
/// (host configuration wins over tenant-stored module values).
/// </summary>
public static class LariQdrantConfigurationExtensions
{
    /// <summary>
    /// Registers the Qdrant vector module when <c>Modules:qdrant:Host</c> is set, and makes Qdrant the host default
    /// <see cref="IVectorStore"/>. Reads <c>Modules:qdrant:Host</c> (a bare host name), <c>Port</c> (gRPC, default 6334),
    /// <c>Https</c>, <c>ApiKey</c> and <c>AllowInsecureApiKey</c>. Call it after the in-memory vector store registration so the
    /// later (Qdrant) registration is the one that resolves. The gRPC client is created lazily: registration does not need a
    /// reachable server. Without a module host, <c>ConnectionStrings:Qdrant</c> (a host name, <c>host:port</c> or an
    /// <c>http</c>/<c>https</c> URI) is used; an API key needs the module host, which keeps a tenant from choosing the server that
    /// receives it. Does nothing when neither is configured.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="ArgumentException">The host is not a bare host name, the port is not from 1 to 65535, a flag is not true or false, the connection string is not valid, or it comes with an API key.</exception>
    public static IServiceCollection AddLariApiQdrantVectorStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var host = configuration["Modules:qdrant:Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Qdrant")))
            {
                return services;
            }

            if (!string.IsNullOrWhiteSpace(configuration["Modules:qdrant:ApiKey"]))
            {
                throw new ArgumentException(
                    "Modules:qdrant:ApiKey needs Modules:qdrant:Host: with only ConnectionStrings:Qdrant a tenant could choose the server that receives the key.");
            }

            return services.AddLariQdrantVectorStore(configuration);
        }

        host = host.Trim();
        if (host.Contains("://", StringComparison.Ordinal)
            || host.StartsWith('[')
            || host.Count(c => c == ':') == 1)
        {
            throw new ArgumentException(
                "Modules:qdrant:Host must be a bare host name; set the gRPC port in Modules:qdrant:Port.");
        }

        var port = 6334;
        var portText = configuration["Modules:qdrant:Port"];
        if (!string.IsNullOrWhiteSpace(portText)
            && (!int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535))
        {
            throw new ArgumentException("Modules:qdrant:Port must be a port number from 1 to 65535.");
        }

        var https = ReadOptionalBool(configuration, "Modules:qdrant:Https");
        var allowInsecureApiKey = ReadOptionalBool(configuration, "Modules:qdrant:AllowInsecureApiKey") ?? false;
        var apiKey = configuration["Modules:qdrant:ApiKey"];

        // The Qdrant connection policy refuses an API key over plain HTTP unless AllowInsecureApiKey is set.
        return services.AddLariQdrantVectorStore(
            host: host,
            port: port,
            https: https,
            apiKey: string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
            allowInsecureApiKey: allowInsecureApiKey);
    }

    private static bool? ReadOptionalBool(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return bool.TryParse(value.Trim(), out var parsed)
            ? parsed
            : throw new ArgumentException($"{key} must be true or false.");
    }
}
