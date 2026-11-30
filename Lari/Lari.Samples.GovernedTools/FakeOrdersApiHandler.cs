using System.Text;

namespace Lari.Samples.GovernedTools;

/// <summary>
/// The HTTP side of the managed API tool: an <see cref="HttpMessageHandler"/> that answers a synthetic orders route and
/// records what it was sent. Registering an <see cref="HttpClient"/> that uses it before the library does makes the managed
/// tool invoker call this handler instead of the network.
/// </summary>
public sealed class FakeOrdersApiHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<string> _requests = [];
    private string? _authorization;

    /// <summary>The request lines received, for example <c>GET /api/orders/ORD-1001</c>.</summary>
    public IReadOnlyList<string> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>The <c>Authorization</c> header of the last request. Only a test reads it; the example never prints it.</summary>
    public string? LastAuthorization
    {
        get
        {
            lock (_gate)
            {
                return _authorization;
            }
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            _authorization = request.Headers.Authorization?.ToString();
        }

        var orderId = request.RequestUri!.Segments[^1].TrimEnd('/');
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($"{{\"orderId\":\"{orderId}\",\"status\":\"shipped\"}}", Encoding.UTF8, "application/json")
        });
    }
}
