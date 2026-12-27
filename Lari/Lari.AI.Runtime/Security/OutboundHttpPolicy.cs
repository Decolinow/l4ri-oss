using System.Net;
using System.Net.Sockets;
using Lari.AI.Core.Generation.Download;

namespace Lari.AI.Runtime.Security;

/// <summary>
/// Builds an <see cref="HttpClient"/> hardened against SSRF for outbound calls
/// initiated on behalf of a model or a tool (managed API tools, fetch_url_content).
/// Blocks loopback, link-local (including the cloud metadata address
/// 169.254.169.254), private, unique-local, and unspecified address ranges by
/// validating the address actually connected to (not just the requested host),
/// which also defeats DNS-rebinding TOCTOU bypasses. Redirects are not
/// followed automatically, since a redirect target must go through the same
/// validation rather than being trusted implicitly.
/// </summary>
public static class OutboundHttpPolicy
{
    /// <summary>
    /// Creates an HTTP client that refuses connections to blocked addresses and does not follow redirects.
    /// </summary>
    public static HttpClient CreateSsrfSafeHttpClient()
        => new(CreateSsrfSafeHandler());

    /// <summary>
    /// Creates a handler that refuses connections to blocked addresses, does not follow redirects and ignores an ambient proxy.
    /// </summary>
    public static SocketsHttpHandler CreateSsrfSafeHandler()
        => CreateSsrfSafeHandler([]);

    /// <summary>
    /// The handler of <see cref="CreateSsrfSafeHandler()"/> with the operator's exception list: a host named exactly in
    /// <paramref name="allowedPrivateHosts"/> may resolve to a loopback or private address. Link-local, cloud metadata,
    /// unspecified and multicast addresses stay blocked for every host. <paramref name="resolver"/> replaces DNS (for tests).
    /// </summary>
    public static SocketsHttpHandler CreateSsrfSafeHandler(
        IReadOnlyCollection<string> allowedPrivateHosts,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(allowedPrivateHosts);
        var allowed = new HashSet<string>(
            allowedPrivateHosts.Select(NormalizeHost).Where(name => name.Length > 0),
            StringComparer.OrdinalIgnoreCase);
        resolver ??= (host, token) => Dns.GetHostAddressesAsync(host, token);
        return new()
        {
            AllowAutoRedirect = false,
            // The client is shared by every tenant and user, so a cookie set by one call must not travel with another.
            UseCookies = false,
            // An ambient proxy (environment variables or system settings) would make
            // the connection target the proxy address, so the address validated in
            // ConnectCallback would be the proxy's rather than the requested host's.
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host;
                var addresses = IPAddress.TryParse(NormalizeHost(host), out var literal)
                    ? [literal]
                    : await resolver(host, cancellationToken).ConfigureAwait(false);
                if (addresses.Length == 0)
                {
                    throw new HttpRequestException($"Could not resolve host '{host}'.");
                }

                var privateAllowed = allowed.Contains(NormalizeHost(host));
                if (Array.Exists(addresses, address => IsBlockedAddress(address)
                        && !(privateAllowed && IsPrivateNetworkAddress(address))))
                {
                    throw new HttpRequestException($"The host '{host}' resolves to a disallowed network address.");
                }

                // Only the addresses just checked are tried: the name is not resolved a second time.
                SocketException? last = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken)
                            .ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException exception)
                    {
                        socket.Dispose();
                        last = exception;
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }

                throw new HttpRequestException($"Could not connect to '{host}'.", last);
            }
        };
    }

    /// <summary>
    /// Whether the policy blocks the address: everything that is not a public unicast destination. An IPv6 address that
    /// embeds an IPv4 one (IPv4-mapped, IPv4-compatible, NAT64, 6to4, Teredo, ISATAP) is judged by the IPv4 address.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (DownloadDestinationGuard.IsForbidden(address))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            // 168.63.129.16 is the Azure platform address every virtual machine can reach.
            return bytes is [168, 63, 129, 16];
        }

        // 2001:db8::/32 documentation and 64:ff9b:1::/48 local-use NAT64.
        return bytes is [0x20, 0x01, 0x0d, 0xb8, ..]
            || bytes is [0x00, 0x64, 0xff, 0x9b, 0x00, 0x01, ..];
    }

    /// <summary>
    /// Whether the address is in one of the ranges an operator may open for a listed host: loopback, private or unique-local.
    /// Link-local and the metadata addresses inside these ranges are never among them.
    /// </summary>
    public static bool IsPrivateNetworkAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // fc00::/7, except the AWS metadata range fd00:ec2::/32.
            return (bytes[0] & 0xFE) == 0xFC && bytes is not [0xfd, 0x00, 0x0e, 0xc2, ..];
        }

        return bytes is [10, ..]
            || bytes is [172, >= 16 and <= 31, ..]
            || bytes is [192, 168, ..]
            || (bytes is [100, >= 64 and <= 127, ..] && bytes is not [100, 100, 100, 200]);
    }

    private static string NormalizeHost(string? host)
        => (host ?? string.Empty).Trim().Trim('[', ']').TrimEnd('.');
}
