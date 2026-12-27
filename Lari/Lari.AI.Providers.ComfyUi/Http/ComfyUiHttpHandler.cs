using System.Net;
using System.Net.Sockets;
using Lari.AI.Providers.ComfyUi.Configuration;

namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>
/// Builds the primary handler of the ComfyUI <see cref="HttpClient"/>. Redirects are never followed. With no
/// <see cref="ComfyUiHostPolicy.PrivateHostNames"/> (the default) it is a plain <see cref="SocketsHttpHandler"/>, as before.
/// With a list, a connection to one of those exact names first resolves the name and refuses it unless every address is
/// loopback or private and none is link-local or metadata: the name stands for a cluster Service, and the check on the
/// address actually connected to defeats a DNS answer that points the name at a public or metadata address. Other hosts
/// connect as usual. An ambient proxy is ignored in that case, so the checked address is the one connected to.
/// </summary>
internal static class ComfyUiHttpHandler
{
    /// <summary>Creates the handler.</summary>
    /// <param name="privateHostNames">The host policy's normalized private host names; empty keeps the plain handler.</param>
    /// <param name="resolve">Replaces DNS in tests.</param>
    public static SocketsHttpHandler Create(
        IReadOnlyCollection<string> privateHostNames,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        if (privateHostNames.Count == 0)
        {
            return handler;
        }

        var listed = new HashSet<string>(
            privateHostNames.Select(name => name.Trim().TrimEnd('.')), StringComparer.OrdinalIgnoreCase);
        resolve ??= (host, token) => Dns.GetHostAddressesAsync(host, token);
        handler.UseProxy = false;
        handler.ConnectCallback = async (context, token) =>
        {
            var host = context.DnsEndPoint.Host.TrimEnd('.');
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (listed.Contains(host))
                {
                    var addresses = await resolve(host, token);
                    if (addresses.Length == 0)
                    {
                        throw new HttpRequestException($"Could not resolve host '{host}'.");
                    }

                    if (!Array.TrueForAll(addresses, ComfyUiBaseUrl.IsPrivateAddress))
                    {
                        throw new HttpRequestException(
                            $"The host '{host}' resolves to a disallowed network address; a name in PrivateHostNames must resolve to a private address.");
                    }

                    await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), token);
                }
                else
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                }

                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return handler;
    }
}
