using System.Net;
using System.Net.Http.Json;
using System.Text;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Simulator;

/// <summary>
/// Reads <c>Modules:whatsapp:Mode</c> (or <c>WHATSAPP_MODE</c>): the simulator acts only on <c>simulator</c>, and stops while the
/// tenant of the host saved the Meta mode.
/// </summary>
internal sealed class ConfigurationSimulatorGate(IConfiguration configuration, IServiceProvider services) : IWhatsAppSimulatorGate
{
    private volatile bool _metaSaved;

    public bool IsEnabled => !_metaSaved && IsSimulatorMode(configuration);

    public async ValueTask<bool> RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (IsSimulatorMode(configuration) && services.GetService<IWhatsAppSettingsStore>() is { } store)
        {
            var tenant = services.GetRequiredService<IOptions<WhatsAppOptions>>().Value.TenantId;
            _metaSaved = (await store.GetAsync(tenant, cancellationToken))?.Mode == WhatsAppMode.Meta;
        }

        return IsEnabled;
    }

    public static bool IsSimulatorMode(IConfiguration configuration)
    {
        var mode = configuration["Modules:whatsapp:Mode"];
        return string.Equals(
            string.IsNullOrEmpty(mode) ? configuration["WHATSAPP_MODE"] : mode, "simulator", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Runs the webhook endpoint the host mapped, inside the process: the same size gate, signature check and inbox as a
/// request from Meta, without a port or a connection.
/// </summary>
internal sealed class InProcessWebhookTransport(IServiceProvider services, string path = "/webhooks/whatsapp") : ISimulatedWebhookTransport
{
    public async Task<int> PostAsync(string body, string signature, CancellationToken cancellationToken)
    {
        var endpoint = services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .FirstOrDefault(e =>
                string.Equals(e.RoutePattern.RawText?.Trim('/'), path.Trim('/'), StringComparison.OrdinalIgnoreCase)
                && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            ?? throw new InvalidOperationException("The WhatsApp webhook is not mapped: call MapWhatsAppWebhooks.");

        await using var scope = services.CreateAsyncScope();
        var bytes = Encoding.UTF8.GetBytes(body);
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = cancellationToken };
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Headers["X-Hub-Signature-256"] = signature;
        context.Request.Body = new MemoryStream(bytes);
        await endpoint.RequestDelegate!(context);
        return context.Response.StatusCode;
    }
}

/// <summary>
/// Sits in front of the Graph API client. In simulator mode it answers every request itself and never calls the inner
/// handler, so nothing reaches the network; in any other mode it only passes the request on.
/// </summary>
internal sealed class SimulatedGraphHandler(IWhatsAppSimulatorGate gate, IServiceProvider services) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!await gate.RefreshAsync(cancellationToken))
        {
            return await base.SendAsync(request, cancellationToken);
        }

        var engine = services.GetRequiredService<WhatsAppSimulatorEngine>();
        var path = request.RequestUri!.AbsolutePath.TrimEnd('/');
        var last = path[(path.LastIndexOf('/') + 1)..];

        if (request.Method == HttpMethod.Post && last == "messages")
        {
            var (id, refusal) = engine.AcceptSend(await request.Content!.ReadAsStringAsync(cancellationToken));
            return refusal is null
                ? Json(HttpStatusCode.OK, new { messaging_product = "whatsapp", messages = new[] { new { id } } })
                : Json(HttpStatusCode.BadRequest, new
                {
                    error = new
                    {
                        message = $"(#{refusal.Code}) {refusal.Message}",
                        type = "OAuthException",
                        code = refusal.Code,
                        error_data = new { messaging_product = "whatsapp", details = refusal.Details },
                        fbtrace_id = "SIMULATED"
                    }
                });
        }

        if (request.Method == HttpMethod.Post && last == "media" && request.Content is MultipartFormDataContent form)
        {
            var file = form.First(part => part.Headers.ContentDisposition?.FileName is not null);
            var id = engine.AcceptUpload(
                await file.ReadAsByteArrayAsync(cancellationToken),
                file.Headers.ContentType?.MediaType ?? "application/octet-stream");
            return Json(HttpStatusCode.OK, new { id });
        }

        if (request.Method == HttpMethod.Get && engine.Media(last) is { } media)
        {
            if (path.StartsWith("/_sim/media/", StringComparison.Ordinal))
            {
                var file = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(media.Content) };
                file.Content.Headers.ContentType = new(media.MimeType);
                return file;
            }

            return Json(HttpStatusCode.OK, new
            {
                id = last,
                mime_type = media.MimeType,
                file_size = media.Content.Length,
                url = new Uri(request.RequestUri, "/_sim/media/" + last).ToString()
            });
        }

        return Json(HttpStatusCode.NotFound, new { error = new { message = "The simulator has no such route.", code = 100 } });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new(status) { Content = JsonContent.Create(body) };
}

/// <summary>The real 24-hour window rule, judged at the simulated time of the recipient.</summary>
internal sealed class SimulatedClockDeliveryPolicy(IWhatsAppSimulatorGate gate, IServiceProvider services) : IChannelOutboxDeliveryPolicy
{
    private readonly ServiceWindowOutboxDeliveryPolicy _window = new();

    public ChannelOutboxDeliveryDecision Decide(ChannelOutboxEntry entry, DateTimeOffset now)
        => _window.Decide(
            entry,
            gate.IsEnabled ? services.GetRequiredService<WhatsAppSimulatorEngine>().NowFor(entry.RecipientId, now) : now);
}

/// <summary>Posts the due delivery statuses while the simulator is on.</summary>
internal sealed class SimulatedStatusService(
    IWhatsAppSimulatorGate gate,
    IServiceProvider services,
    ILogger<SimulatedStatusService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (!await gate.RefreshAsync(stoppingToken))
                    {
                        continue;
                    }

                    await services.GetRequiredService<WhatsAppSimulatorEngine>().PumpStatusesAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning(exception, "The WhatsApp simulator could not post a status.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
