using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.WhatsApp.Simulator;

/// <summary>One request the fake Graph API received.</summary>
/// <param name="Host">The <c>Host</c> header of the request (the loopback address the adapter was pointed at).</param>
/// <param name="Path">The request path, for example <c>/v23.0/100000000000001/messages</c>.</param>
/// <param name="Type">The Graph message type: <c>text</c> or <c>template</c>.</param>
/// <param name="To">The recipient.</param>
/// <param name="Text">The text body, or the template name for a template message.</param>
/// <param name="HadBearerToken">Whether an <c>Authorization: Bearer</c> header was present. The token itself is not kept.</param>
public sealed record GraphRequest(string Host, string Path, string Type, string To, string Text, bool HadBearerToken);

/// <summary>
/// A loopback imitation of the Graph API send route (<c>POST /{version}/{phone-number-id}/messages</c>). It records
/// each request and answers with a sequential message id (<c>wamid.FAKE-0001</c>), which the simulator later uses in
/// status webhooks. The adapter is pointed at it through <c>Modules:whatsapp:GraphApiBaseUrl</c>.
/// </summary>
public sealed class FakeGraphServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<GraphRequest> _requests = [];
    private int _sequence;

    private FakeGraphServer(WebApplication app, Uri baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    /// <summary>The base address to give the adapter, for example <c>http://127.0.0.1:5123/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>The requests received so far, in order.</summary>
    public IReadOnlyList<GraphRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>Starts the server on a free loopback port.</summary>
    public static async Task<FakeGraphServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.None);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeGraphServer? server = null;

        app.MapPost("/{version}/{phoneNumberId}/messages", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString() ?? string.Empty;
            // A business-scoped user id is sent in "recipient" instead of "to".
            var to = (root.TryGetProperty("to", out var phone) ? phone : root.GetProperty("recipient")).GetString() ?? string.Empty;
            var text = type switch
            {
                "text" => root.GetProperty("text").GetProperty("body").GetString() ?? string.Empty,
                "template" => root.GetProperty("template").GetProperty("name").GetString() ?? string.Empty,
                _ => string.Empty
            };
            var bearer = context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal);
            var id = server!.Record(new GraphRequest(
                context.Request.Host.ToString(), context.Request.Path.ToString(), type, to, text, bearer));
            return Results.Json(new
            {
                messaging_product = "whatsapp",
                contacts = new[] { new { input = to, wa_id = to } },
                messages = new[] { new { id } }
            });
        });

        await app.StartAsync();
        var address = app.Urls.First();
        server = new FakeGraphServer(app, new Uri(address.EndsWith('/') ? address : address + "/"));
        return server;
    }

    private string Record(GraphRequest request)
    {
        lock (_gate)
        {
            _requests.Add(request);
            return string.Create(CultureInfo.InvariantCulture, $"wamid.FAKE-{++_sequence:D4}");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
