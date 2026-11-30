using System.Net;
using System.Net.Sockets;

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
    public static SocketsHttpHandler CreateSsrfSafeHandler() => new()
    {
        AllowAutoRedirect = false,
        // An ambient proxy (environment variables or system settings) would make
        // the connection target the proxy address, so the address validated in
        // ConnectCallback would be the proxy's rather than the requested host's.
        UseProxy = false,
        ConnectCallback = async (context, cancellationToken) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(
                context.DnsEndPoint.Host,
                cancellationToken);
            if (addresses.Length == 0)
            {
                throw new HttpRequestException(
                    $"Could not resolve host '{context.DnsEndPoint.Host}'.");
            }

            if (Array.Exists(addresses, IsBlockedAddress))
            {
                throw new HttpRequestException(
                    $"The host '{context.DnsEndPoint.Host}' resolves to a disallowed network address.");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(
                    new IPEndPoint(addresses[0], context.DnsEndPoint.Port),
                    cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <summary>
    /// Whether the policy blocks the address: loopback, unspecified, private, link-local and unique-local ranges; IPv4-mapped, NAT64 and 6to4 addresses are judged by the IPv4 address they carry.
    /// </summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.None))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var v6 = address.GetAddressBytes();

            // NAT64 (64:ff9b::/96) and 6to4 (2002::/16) carry an IPv4 address; the embedded one decides.
            var isNat64 = v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b
                && v6.Skip(4).Take(8).All(value => value == 0);
            if (isNat64)
            {
                return IsBlockedAddress(new IPAddress(v6.AsSpan(12, 4)));
            }

            if (v6[0] == 0x20 && v6[1] == 0x02)
            {
                return IsBlockedAddress(new IPAddress(v6.AsSpan(2, 4)));
            }

            return address.IsIPv6LinkLocal
                || address.IsIPv6SiteLocal
                || address.IsIPv6UniqueLocal
                || address.IsIPv6Multicast
                || (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8); // 2001:db8::/32 documentation
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] switch
        {
            0 => true,           // 0.0.0.0/8 - "this network"
            10 => true,          // 10.0.0.0/8 - private
            127 => true,         // 127.0.0.0/8 - loopback
            169 => bytes[1] == 254, // 169.254.0.0/16 - link-local / cloud metadata
            172 => bytes[1] is >= 16 and <= 31, // 172.16.0.0/12 - private
            192 => bytes[1] == 168 // 192.168.0.0/16 - private
                || (bytes[1] == 0 && bytes[2] is 0 or 2), // 192.0.0.0/24 protocol assignments, 192.0.2.0/24 documentation
            198 => bytes[1] is 18 or 19 // 198.18.0.0/15 - benchmarking
                || (bytes[1] == 51 && bytes[2] == 100), // 198.51.100.0/24 - documentation
            203 => bytes[1] == 0 && bytes[2] == 113, // 203.0.113.0/24 - documentation
            >= 224 => true, // 224.0.0.0/4 multicast and 240.0.0.0/4 reserved (includes broadcast)
            100 => bytes[1] is >= 64 and <= 127, // 100.64.0.0/10 - carrier-grade NAT
            _ => false
        };
    }
}
