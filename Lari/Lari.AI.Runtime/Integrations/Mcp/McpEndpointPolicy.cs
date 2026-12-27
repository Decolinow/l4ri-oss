using System.Net;
using System.Net.Sockets;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Runtime.Security;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>An address of a remote MCP server (or one the server announced) that the operator policy does not accept.</summary>
public sealed class McpEndpointRejectedException(string message) : ArgumentException(message);

/// <summary>
/// The operator rule for the address of a remote MCP server, built from <see cref="McpRemoteOptions"/>. It decides before
/// anything is sent: a credential header is only ever attached to a request whose address passed here. The rules are:
/// an absolute <c>https</c> URL (<c>http</c> only for a loopback host listed by its exact name when
/// <see cref="McpRemoteOptions.AllowInsecureLoopback"/> is set), no user info or fragment, no query in the configured URL, a
/// host listed in <see cref="McpRemoteOptions.AllowedHosts"/>, and no connection to a private, link-local, reserved or
/// (without the loopback opt-in) loopback address. Redirects are never followed (see <see cref="CreateHandler"/>).
/// </summary>
public sealed class McpEndpointPolicy
{
    private const string HostsKey = McpRemoteOptions.ConfigurationSection + ":AllowedHosts";
    private readonly McpRemoteOptions _options;
    private readonly string _subject;
    private readonly string _hostsKey;

    /// <summary>Creates the policy for MCP servers from the remote options.</summary>
    public McpEndpointPolicy(McpRemoteOptions options)
        : this(options, "MCP server", HostsKey)
    {
    }

    /// <param name="options">The host list, loopback opt-in and timeouts this policy applies.</param>
    /// <param name="subject">What the address belongs to, for messages (<c>MCP server</c>, <c>authorization server</c>).</param>
    /// <param name="hostsKey">The configuration key that lists the hosts, for messages.</param>
    internal McpEndpointPolicy(McpRemoteOptions options, string subject, string hostsKey)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _subject = subject;
        _hostsKey = hostsKey;
    }

    /// <summary>False when the operator lists no host: remote MCP servers are not available.</summary>
    public bool IsEnabled => _options.AllowedHosts.Count > 0;

    /// <summary>The remote options the policy enforces.</summary>
    public McpRemoteOptions Options => _options;

    /// <summary>
    /// Validates the URL of a configured server and returns it. Throws <see cref="McpEndpointRejectedException"/> with a message
    /// that names the host and the setting, never user info.
    /// </summary>
    public Uri ValidateConfigured(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new McpEndpointRejectedException("The MCP server URL is required.");
        }

        if (!IsEnabled)
        {
            throw new McpEndpointRejectedException(
                $"Remote MCP servers are not enabled on this host. The host operator must list the server's host in {HostsKey}.");
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new McpEndpointRejectedException("The MCP server URL must be an absolute http or https URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new McpEndpointRejectedException(
                "The MCP server URL must not contain credentials. Use the authentication of the server with a secret instead.");
        }

        if (!string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.Query))
        {
            throw new McpEndpointRejectedException(
                "The MCP server URL must not contain a query string or a fragment. Use the authentication of the server for a credential.");
        }

        CheckEndpoint(uri);
        return uri;
    }

    /// <summary>
    /// Validates the address the server announced in the <c>endpoint</c> event of a legacy SSE stream. It is resolved against
    /// the address of the stream and must keep the same scheme, host and port; a query string is allowed (servers put their
    /// session id there). The same host, scheme and address rules apply as for the configured URL.
    /// </summary>
    public Uri ValidateAnnouncedEndpoint(Uri streamUri, string? announced)
    {
        ArgumentNullException.ThrowIfNull(streamUri);
        var text = announced?.Trim();
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl)
            || !Uri.TryCreate(streamUri, text, out var uri)
            || !uri.IsAbsoluteUri)
        {
            throw new McpEndpointRejectedException("The MCP server announced a message endpoint that is not a valid address.");
        }

        if (!string.Equals(uri.Scheme, streamUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.IdnHost, streamUri.IdnHost, StringComparison.OrdinalIgnoreCase)
            || uri.Port != streamUri.Port)
        {
            throw new McpEndpointRejectedException(
                "The MCP server announced a message endpoint on a different origin than its event stream; it was not used.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new McpEndpointRejectedException("The MCP server announced a message endpoint with credentials or a fragment; it was not used.");
        }

        CheckEndpoint(uri);
        return uri;
    }

    /// <summary>
    /// Validates an address a third party named (a metadata, authorization, token, registration or revocation endpoint): an
    /// absolute URL with no user info or fragment (a query is allowed), on a listed host, under the same scheme and address
    /// rules as a configured server. Throws <see cref="McpEndpointRejectedException"/>.
    /// </summary>
    internal Uri ValidateEndpoint(string? url)
    {
        if (!IsEnabled)
        {
            throw new McpEndpointRejectedException(
                $"No {_subject} host is allowed on this host. The host operator must list it in {_hostsKey}.");
        }

        if (string.IsNullOrWhiteSpace(url)
            || url.Any(char.IsControl)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new McpEndpointRejectedException($"The {_subject} named an address that is not a valid http or https URL.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new McpEndpointRejectedException($"The {_subject} named an address with credentials or a fragment; it was not used.");
        }

        CheckEndpoint(uri);
        return uri;
    }

    private void CheckEndpoint(Uri uri)
    {
        var host = NormalizeHost(uri.IdnHost);
        if (!ProviderEndpointPolicy.IsHostAllowed(host, _options.AllowedHosts))
        {
            throw new McpEndpointRejectedException($"The {_subject} host '{uri.Host}' is not in {_hostsKey}.");
        }

        var loopbackAllowed = IsLoopbackOptIn(host);
        if (uri.Scheme == Uri.UriSchemeHttp && !loopbackAllowed)
        {
            throw new McpEndpointRejectedException(
                $"The {_subject} URL must use https. http is accepted only for a loopback host listed by its exact name "
                + $"when {McpRemoteOptions.ConfigurationSection}:AllowInsecureLoopback is true.");
        }

        if (IPAddress.TryParse(host, out var address) && !IsAddressPermitted(address, host))
        {
            throw new McpEndpointRejectedException($"The {_subject} host '{uri.Host}' is a disallowed network address.");
        }
    }

    /// <summary>True for a loopback host that the operator listed by its exact name while the loopback opt-in is on.</summary>
    internal bool IsLoopbackOptIn(string host)
    {
        var name = NormalizeHost(host);
        var loopback = name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(name, out var ip) && IPAddress.IsLoopback(ip));
        return _options.AllowInsecureLoopback
            && loopback
            && _options.AllowedHosts.Any(entry => NormalizeHost(entry).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when a connection to <paramref name="address"/> is acceptable for <paramref name="host"/>: any address the shared
    /// outbound policy accepts, and a loopback address only under the loopback opt-in for an exactly listed host.
    /// </summary>
    internal bool IsAddressPermitted(IPAddress address, string host)
    {
        if (!OutboundHttpPolicy.IsBlockedAddress(address))
        {
            return true;
        }

        var mapped = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(mapped) && IsLoopbackOptIn(host);
    }

    /// <summary>
    /// A primary handler that never follows a redirect, ignores the ambient proxy and connects only to addresses the policy
    /// accepts. The address is checked after name resolution, on the one connected to, so a name that resolves to a private
    /// address (or changes its answer between checks) is refused like the shared outbound client of API tools.
    /// </summary>
    public SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        // The handler is shared by every tenant and user: a cookie set for one caller must not be sent with another's request.
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new HttpRequestException($"Could not resolve host '{host}'.");
            }

            if (Array.Exists(addresses, address => !IsAddressPermitted(address, host)))
            {
                throw new HttpRequestException($"The host '{host}' resolves to a disallowed network address.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    private static string NormalizeHost(string? host)
        => (host ?? string.Empty).Trim().Trim('[', ']').TrimStart('.').TrimEnd('.');
}
