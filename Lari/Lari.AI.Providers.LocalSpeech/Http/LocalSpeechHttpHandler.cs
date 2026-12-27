using System.Net;
using System.Net.Sockets;

namespace Lari.AI.Providers.LocalSpeech.Http;

/// <summary>
/// The connection rule of the provider, shared by HTTP and WebSocket calls: no proxy, no redirects, and the address
/// actually connected to must be loopback or private.
/// </summary>
internal static class LocalSpeechHttpHandler
{
    public static SocketsHttpHandler Create(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        resolve ??= (host, token) => Dns.GetHostAddressesAsync(host, token);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = async (context, token) =>
            {
                var host = context.DnsEndPoint.Host.Trim('[', ']');
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, token).ConfigureAwait(false);
                if (addresses.Length == 0 || !Array.TrueForAll(addresses, IsInternal))
                {
                    throw new HttpRequestException($"The host '{host}' does not resolve to an internal address only.");
                }

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    // "localhost" resolves to both families, and the service may listen on one of them.
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    /// <summary>True for loopback, 10/8, 172.16/12, 192.168/16 and fc00::/7.</summary>
    public static bool IsInternal(IPAddress address)
    {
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
            // fd00:ec2::254 is a cloud metadata address inside the unique local range.
            return (bytes[0] & 0xFE) == 0xFC && !address.Equals(IPAddress.Parse("fd00:ec2::254"));
        }

        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }
}
