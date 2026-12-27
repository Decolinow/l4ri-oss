using System.Net;
using System.Net.Sockets;

namespace Lari.AI.Core.Generation.Download;

/// <summary>
/// Creates the primary HTTP handler of a provider client that downloads results. Redirects are never followed
/// automatically (<see cref="SafeMediaDownloader"/> follows at most one by hand and checks it), and every connection
/// resolves the name itself and refuses a destination that <see cref="DownloadDestinationGuard"/> forbids, so a public
/// name that resolves to a private address cannot reach it.
/// <para>
/// The guard judges the address the socket connects to. Behind an egress proxy on a private address, pass
/// <c>allowPrivateDestinations: true</c> and enforce the destination policy at the proxy instead.
/// </para>
/// </summary>
public static class SafeMediaHttpHandler
{
    /// <summary>
    /// Creates the handler. <paramref name="resolver"/> replaces DNS (for tests). A connection to the host and port of one of
    /// the <paramref name="trustedOrigins"/>, the addresses the operator configured, is not judged; every other destination is.
    /// </summary>
    public static SocketsHttpHandler Create(
        bool allowPrivateDestinations = false,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        IReadOnlyCollection<Uri>? trustedOrigins = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (!allowPrivateDestinations)
        {
            var trusted = trustedOrigins?.ToArray() ?? [];
            handler.ConnectCallback = (context, cancellationToken) => ConnectAsync(context, resolver, trusted, cancellationToken);
        }

        return handler;
    }

    private static async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver,
        IReadOnlyList<Uri> trusted,
        CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        var operatorConfigured = trusted.Any(origin => origin.Port == endPoint.Port
            && string.Equals(origin.IdnHost.Trim('[', ']'), endPoint.Host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase));
        var addresses = operatorConfigured
            ? await (resolver ?? ((host, token) => Dns.GetHostAddressesAsync(host, token)))(endPoint.Host, cancellationToken)
                .ConfigureAwait(false)
            : await DownloadDestinationGuard.ResolveAllowedAsync(endPoint.Host, resolver, cancellationToken)
                .ConfigureAwait(false);

        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception exception) when (exception is SocketException)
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

        throw new HttpRequestException($"Could not connect to '{endPoint.Host}'.", last);
    }
}
