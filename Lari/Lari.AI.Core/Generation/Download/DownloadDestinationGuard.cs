using System.Net;
using System.Net.Sockets;

namespace Lari.AI.Core.Generation.Download;

/// <summary>
/// Decides whether a resolved destination may receive a provider download. Loopback, private, link-local,
/// carrier-grade NAT (which holds the Alibaba metadata address), reserved and multicast addresses are refused, and an
/// IPv6 address that embeds an IPv4 one (IPv4-mapped, NAT64, 6to4, Teredo, ISATAP) is judged by the IPv4 address it
/// carries.
/// </summary>
public static class DownloadDestinationGuard
{
    /// <summary>True when <paramref name="address"/> is not a public unicast destination.</summary>
    public static bool IsForbidden(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        address = Unwrap(address);
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return IsForbiddenV4(address.GetAddressBytes());
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return true;
        }

        var b = address.GetAddressBytes();
        return IPAddress.IsLoopback(address)
            || address.Equals(IPAddress.IPv6Any)
            || address.IsIPv6LinkLocal
            || address.IsIPv6SiteLocal
            || address.IsIPv6Multicast
            || (b[0] & 0xFE) == 0xFC;
    }

    /// <summary>
    /// Resolves <paramref name="host"/> and returns its addresses, or throws when the name resolves to nothing or to
    /// any forbidden address (a name that mixes public and private answers is refused as a whole).
    /// </summary>
    public static async Task<IReadOnlyList<IPAddress>> ResolveAllowedAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        IPAddress[] addresses;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await (resolver ?? DefaultResolve)(host, cancellationToken).ConfigureAwait(false);
        }

        if (addresses.Length == 0)
        {
            throw new HttpRequestException($"The download host '{host}' did not resolve to an address.");
        }

        if (addresses.Any(IsForbidden))
        {
            throw new HttpRequestException($"The download host '{host}' resolves to an address that is not allowed.");
        }

        return addresses;
    }

    private static Task<IPAddress[]> DefaultResolve(string host, CancellationToken cancellationToken)
        => Dns.GetHostAddressesAsync(host, cancellationToken);

    private static bool IsForbiddenV4(byte[] b)
        => b[0] == 0
            || b[0] == 10
            || b[0] == 127
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
            || (b[0] == 198 && b[1] is 18 or 19)
            || (b[0] == 198 && b[1] == 51 && b[2] == 100)
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)
            || b[0] >= 224;

    internal static IPAddress Unwrap(IPAddress address)
    {
        for (var depth = 0; depth < 3 && address.AddressFamily == AddressFamily.InterNetworkV6; depth++)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                return address.MapToIPv4();
            }

            var b = address.GetAddressBytes();
            var upperZero = b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0;
            if (upperZero && !address.Equals(IPAddress.IPv6Any) && !address.Equals(IPAddress.IPv6Loopback))
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else if (b[0] == 0x20 && b[1] == 0x02)
            {
                address = new IPAddress(b.AsSpan(2, 4));
            }
            else if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            {
                address = new IPAddress([(byte)(b[12] ^ 0xFF), (byte)(b[13] ^ 0xFF), (byte)(b[14] ^ 0xFF), (byte)(b[15] ^ 0xFF)]);
            }
            else if ((b[8] is 0x00 or 0x02) && b[9] == 0x00 && b[10] == 0x5E && b[11] == 0xFE)
            {
                address = new IPAddress(b.AsSpan(12, 4));
            }
            else
            {
                return address;
            }
        }

        return address;
    }
}
