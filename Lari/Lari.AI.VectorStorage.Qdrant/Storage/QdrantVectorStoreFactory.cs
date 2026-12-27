using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Memory.Ports;
using Qdrant.Client;

namespace Lari.AI.VectorStorage.Qdrant.Storage;

internal sealed class QdrantVectorStoreFactory : IVectorStoreFactory, IDurableMemoryComponent
{
    public string DurableComponentName => "Qdrant vector store";

    private const string DefaultHost = "localhost";
    private const int DefaultPort = 6334;

    private readonly string _moduleName;

    private readonly QdrantConnection? _hostConnection;

    public QdrantVectorStoreFactory(string moduleName = "qdrant", QdrantConnection? hostConnection = null)
    {
        _moduleName = moduleName;
        _hostConnection = hostConnection;
    }

    public string ModuleName => _moduleName;

    public IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var connection = ResolveConnection(config);
        var client = new QdrantClient(connection.Host, connection.Port, connection.Https, connection.ApiKey);
        // The store owns this client: the module cache disposes the store when the configuration it was built from is replaced.
        return new QdrantVectorStore(client, ownsClient: true);
    }

    internal QdrantConnection ResolveConnection(IReadOnlyDictionary<string, string> config)
    {
        var host = config.TryGetValue("Host", out var hostValue) && !string.IsNullOrWhiteSpace(hostValue)
            ? hostValue
            : DefaultHost;
        if (host.Contains("://", StringComparison.Ordinal)
            || host.StartsWith('[')
            || host.Count(c => c == ':') == 1)
        {
            throw new ArgumentException(
                "The Qdrant 'Host' value must be a bare host name; set the port in 'Port' instead of 'host:port'.");
        }

        var port = config.TryGetValue("Port", out var portValue) && int.TryParse(portValue, out var parsedPort)
            ? parsedPort
            : DefaultPort;
        var https = TryParseBool(config, "Https");
        var apiKey = config.TryGetValue("ApiKey", out var apiKeyValue) && !string.IsNullOrWhiteSpace(apiKeyValue)
            ? apiKeyValue
            : null;
        var allowInsecureApiKey = TryParseBool(config, "AllowInsecureApiKey") ?? false;

        // Host and port left at the declared defaults mean that nobody chose an endpoint for this module: it is the server the
        // host wired (for example from a connection string), not whatever listens on localhost.
        if (_hostConnection is not null && apiKey is null && host == DefaultHost && port == DefaultPort)
        {
            return _hostConnection;
        }

        return QdrantConnectionPolicy.Resolve(host, port, https, apiKey, allowInsecureApiKey);
    }

    private static bool? TryParseBool(IReadOnlyDictionary<string, string> config, string key)
        => config.TryGetValue(key, out var value) && bool.TryParse(value, out var parsed)
            ? parsed
            : null;
}

/// <summary>A resolved Qdrant connection: the transport choice has already been validated.</summary>
internal sealed record QdrantConnection(string Host, int Port, bool Https, string? ApiKey);

internal sealed record QdrantEndpoint(string Host, int Port, bool Https);

/// <summary>Parses host-side Qdrant endpoint values.</summary>
internal static class QdrantEndpointParser
{
    /// <summary>
    /// Accepts a bare host name, <c>host:port</c>, <c>[ipv6]:port</c> or an absolute
    /// <c>http</c>/<c>https</c> URI. TLS is only selected through an <c>https://</c> URI.
    /// </summary>
    /// <exception cref="ArgumentException">The value is empty, has an unsupported scheme, an empty host or an invalid port.</exception>
    public static QdrantEndpoint Parse(
        string endpoint,
        string defaultHost = "localhost",
        int defaultPort = 6334,
        string configurationKey = "ConnectionStrings:Qdrant")
    {
        var value = endpoint?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' is empty.");
        }

        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || !(uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException(
                    $"The Qdrant endpoint in '{configurationKey}' must be a host, host:port or an absolute http/https URI.");
            }

            var uriHost = uri.Host.Trim('[', ']');
            if (uriHost.Length == 0)
            {
                throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' has an empty host.");
            }

            return new QdrantEndpoint(
                uriHost,
                uri.IsDefaultPort ? defaultPort : uri.Port,
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
        }

        string host;
        string? portText = null;
        if (value.StartsWith('['))
        {
            var close = value.IndexOf(']');
            if (close < 0)
            {
                throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' has an unterminated IPv6 address.");
            }

            host = value[1..close];
            var rest = value[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' is not a valid [ipv6]:port value.");
                }

                portText = rest[1..];
            }
        }
        else if (value.Count(c => c == ':') == 1)
        {
            var colon = value.IndexOf(':');
            host = value[..colon];
            portText = value[(colon + 1)..];
        }
        else
        {
            host = value;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' has an empty host.");
        }

        var port = defaultPort;
        if (portText is not null
            && (!int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535))
        {
            throw new ArgumentException($"The Qdrant endpoint in '{configurationKey}' has an invalid port; use 1-65535.");
        }

        return new QdrantEndpoint(host, port, Https: false);
    }
}

/// <summary>
/// Chooses the transport for a Qdrant connection. The API key is only ever
/// sent over TLS by default: when an API key is configured and no explicit
/// <c>Https</c> is given, HTTPS is used. Sending the key over plain HTTP
/// requires an explicit HTTP choice and an explicit
/// <c>allowInsecureApiKey</c> override; otherwise the connection is refused.
/// </summary>
internal static class QdrantConnectionPolicy
{
    public static QdrantConnection Resolve(string host, int port, bool? https, string? apiKey, bool allowInsecureApiKey)
    {
        var hasApiKey = !string.IsNullOrWhiteSpace(apiKey);
        var useHttps = https ?? hasApiKey;

        if (hasApiKey && !useHttps && !allowInsecureApiKey)
        {
            throw new InvalidOperationException(
                "Refusing to send the Qdrant API key over plain HTTP. Enable Https, or set AllowInsecureApiKey explicitly to override.");
        }

        return new QdrantConnection(host, port, useHttps, hasApiKey ? apiKey : null);
    }
}
