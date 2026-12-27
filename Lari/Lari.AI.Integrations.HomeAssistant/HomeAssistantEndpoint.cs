using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Runtime.Home;
using Lari.AI.Runtime.Security;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>
/// The only address one connection may reach. Redirects are not followed; loopback and private addresses are open for this
/// host alone; the cluster is closed (<see cref="HomeAddressPolicy"/>); plain http never leaves the home network.
/// </summary>
internal sealed class HomeAssistantEndpoint : IDisposable
{
    private readonly HttpClient _http;
    private readonly Uri _baseUrl;

    /// <exception cref="HttpRequestException">The address can never be a home.</exception>
    public HomeAssistantEndpoint(
        Uri baseUrl, string token, bool allowLoopback, HomeOptions home,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver)
    {
        if (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps)
            throw new HttpRequestException("The address of the home must be http or https.");
        resolver ??= (host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken);

        void Check(IPAddress[] addresses)
        {
            if (HomeAddressPolicy.Refusal(baseUrl, addresses, home, allowLoopback) is { } refusal)
                throw new HttpRequestException(refusal);
        }

        // A literal address does not go through the resolver, so it is checked here.
        if (IPAddress.TryParse(baseUrl.IdnHost, out var literal)) Check([literal]);

        var handler = OutboundHttpPolicy.CreateSsrfSafeHandler([baseUrl.IdnHost], async (host, cancellationToken) =>
        {
            var addresses = await resolver(host, cancellationToken).ConfigureAwait(false);
            Check(addresses);
            return addresses;
        });
        // No connection is reused, so the handler never sends an action a second time on its own.
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 32 * 1024 * 1024 };
        _baseUrl = new Uri(baseUrl.GetLeftPart(UriPartial.Authority));
        Token = token;
    }

    /// <summary>The token, for the authentication message of the socket only.</summary>
    public string Token { get; }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUrl, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return _http.SendAsync(request, cancellationToken);
    }

    public async Task<ClientWebSocket> OpenSocketAsync(CancellationToken cancellationToken)
    {
        var address = new UriBuilder(new Uri(_baseUrl, "/api/websocket"))
        {
            Scheme = _baseUrl.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs,
            Port = _baseUrl.Port
        }.Uri;
        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(address, _http, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _http.Dispose();
}
