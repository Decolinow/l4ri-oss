using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

[Collection(GlobalLoggerCollection.Name)]
public sealed class LogExportHandlerTests : IDisposable
{
    public void Dispose() => Log.CloseAndFlush();

    private sealed class FakeReceiver : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<(Uri? Uri, byte[] Body)> _requests = [];

        public IReadOnlyList<(Uri? Uri, byte[] Body)> Requests
        {
            get
            {
                lock (_gate) return _requests.ToArray();
            }
        }

        public bool Contains(string text) =>
            Requests.Any(r => r.Body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

        public List<Dictionary<string, string>> Headers { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (request.Content?.Headers.ContentEncoding.Contains("gzip") == true)
            {
                using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress);
                using var plain = new MemoryStream();
                await gzip.CopyToAsync(plain, cancellationToken);
                body = plain.ToArray();
            }

            lock (_gate)
            {
                _requests.Add((request.RequestUri, body));
                Headers.Add(request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }
    }

    private static WebApplicationBuilder CreateBuilder(FakeReceiver receiver, params (string Key, string? Value)[] entries)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = "Lari.Tests" });
        builder.Configuration.AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)));
        builder.UseLariLogExportHandler(receiver);
        return builder;
    }

    [Fact]
    public void OtlpHttp_ExportsThroughTheInjectedHandlerWithTheServiceNameAndFilteredProperties()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(
            receiver,
            ("Lari:Observability:Otlp:Endpoint", "http://alloy.test:4318"),
            ("Lari:Observability:Otlp:Protocol", "http/protobuf"),
            ("Lari:Observability:ServiceName", "lari-example"));
        builder.ConfigureLariObservability();

        Log.ForContext("RequestId", "0HN-req").ForContext("Route", "/api/runs").Information("Handled {Outcome}", "ok");
        Log.CloseAndFlush();

        Assert.Equal("/v1/logs", receiver.Requests[0].Uri!.AbsolutePath);
        Assert.True(receiver.Contains("Handled"));
        Assert.True(receiver.Contains("lari-example"));
        Assert.True(receiver.Contains("route"));
        Assert.False(receiver.Contains("RequestId"));
        Assert.False(receiver.Contains("0HN-req"));
    }

    [Fact]
    public void OtlpHttp_SendsTheOtlpHeadersFromTheEnvironmentVariables_LogsVariableWinning()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(
            receiver,
            ("Lari:Observability:Otlp:Endpoint", "http://alloy.test:4318"),
            ("Lari:Observability:Otlp:Protocol", "http/protobuf"),
            ("OTEL_EXPORTER_OTLP_HEADERS", "authorization=shared-secret"),
            ("OTEL_EXPORTER_OTLP_LOGS_HEADERS", "authorization=Bearer%20logs-secret,x-scope-orgid=t1"));
        builder.ConfigureLariObservability();

        Log.Information("Handled {Outcome}", "ok");
        Log.CloseAndFlush();

        Assert.NotEmpty(receiver.Headers);
        Assert.All(receiver.Headers, h =>
        {
            Assert.Equal("Bearer logs-secret", h["authorization"]);
            Assert.Equal("t1", h["x-scope-orgid"]);
        });
        // Header values are secrets: they never reach the exported log body.
        Assert.False(receiver.Contains("logs-secret"));
    }

    [Fact]
    public void OtlpHttp_AMalformedHeaderListStopsTheHostAtStartWithoutTheValue()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(
            receiver,
            ("Lari:Observability:Otlp:Endpoint", "http://alloy.test:4318"),
            ("Lari:Observability:Otlp:Protocol", "http/protobuf"),
            ("OTEL_EXPORTER_OTLP_HEADERS", "bad name=topsecret"));

        var error = Assert.Throws<FormatException>(() => builder.ConfigureLariObservability());

        Assert.DoesNotContain("topsecret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OtlpHttp_RedactionStillRunsBeforeTheSink()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(
            receiver,
            ("Lari:Observability:Otlp:Endpoint", "http://alloy.test:4318"),
            ("Lari:Observability:Otlp:Protocol", "http/protobuf"));
        builder.ConfigureLariObservability();

        Log.Information("Mail to {Address}", "maria@example.com");
        Log.CloseAndFlush();

        Assert.True(receiver.Contains("Mail to"));
        Assert.False(receiver.Contains("maria@example.com"));
    }

    [Fact]
    public void ExcludedPropertiesKey_IsAppliedByTheHostApplier()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(
            receiver,
            ("Lari:Observability:Otlp:Endpoint", "http://alloy.test:4318"),
            ("Lari:Observability:Otlp:Protocol", "http/protobuf"),
            ("Lari:Observability:Otlp:Logs:ExcludedProperties", "Secretish"));
        builder.ConfigureLariObservability();

        Log.ForContext("RequestId", "0HN-req").ForContext("Secretish", "internal-value").Information("custom");
        Log.CloseAndFlush();

        Assert.True(receiver.Contains("0HN-req"));
        Assert.False(receiver.Contains("internal-value"));
    }

    [Fact]
    public void LokiPath_PushesThroughTheInjectedHandler()
    {
        var receiver = new FakeReceiver();
        var builder = CreateBuilder(receiver, ("Logging:Loki:Url", "http://loki.test:3100"));
        builder.ConfigureLariObservability();

        Log.Information("Loki event {Outcome}", "pushed");
        Log.CloseAndFlush();

        Assert.NotEmpty(receiver.Requests);
        Assert.Equal("/loki/api/v1/push", receiver.Requests[0].Uri!.AbsolutePath);
        Assert.True(receiver.Contains("Loki event"));
    }
}
