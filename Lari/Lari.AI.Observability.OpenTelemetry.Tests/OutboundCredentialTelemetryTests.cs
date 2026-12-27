using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Lari.AI.Observability.OpenTelemetry.Tests;

/// <summary>
/// A provider key sent in a header or in a query string must not show up in what the framework's telemetry pipeline records
/// about the outgoing call: span tags, metric tags or the HTTP client's own log lines at their most verbose level.
/// </summary>
public sealed class OutboundCredentialTelemetryTests
{
    private const string HeaderKey = "fake-header-key-0123456789";
    private const string QueryKey = "fake-query-key-9876543210";

    [Fact]
    public async Task AKeyInAHeaderOrAQueryString_ReachesNoSpanMetricOrLog()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var spans = new ConcurrentQueue<string>();
        var logs = new ConcurrentQueue<string>();
        var metricTags = new ConcurrentQueue<string>();

        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, self) =>
        {
            if (instrument.Meter.Name == "System.Net.Http") self.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<double>((instrument, _, tags, _) => metricTags.Enqueue(Describe(instrument.Name, tags.ToArray())));
        meters.Start();

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Logging.AddProvider(new CapturingLoggerProvider(logs));
        builder.AddLariOpenTelemetry(new LariOpenTelemetryOptions { ExportersEnabled = false });
        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(new CapturingProcessor(spans)));
        builder.Services.AddHttpClient("provider");
        using var host = builder.Build();
        await host.StartAsync(cancellation);

        var served = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            context.Response.StatusCode = 401;
            context.Response.Close();
        }, cancellation);

        var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("provider");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models?key={QueryKey}&alt=sse");
        request.Headers.Add("x-goog-api-key", HeaderKey);
        using var response = await client.SendAsync(request, cancellation);
        await served;
        await host.StopAsync(cancellation);

        Assert.Contains(spans, span => span.Contains("/v1/models", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("/v1/models", StringComparison.Ordinal));
        Assert.NotEmpty(metricTags);
        foreach (var recorded in spans.Concat(logs).Concat(metricTags))
        {
            Assert.DoesNotContain(HeaderKey, recorded, StringComparison.Ordinal);
            Assert.DoesNotContain(QueryKey, recorded, StringComparison.Ordinal);
        }
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static string Describe(string name, IEnumerable<KeyValuePair<string, object?>> tags)
        => name + " " + string.Join(" ", tags.Select(tag => $"{tag.Key}={tag.Value}"));

    private sealed class CapturingProcessor(ConcurrentQueue<string> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
            => spans.Enqueue(Describe(data.DisplayName, data.TagObjects) + " " + data.StatusDescription
                + " " + string.Join(" ", data.Events.Select(e => Describe(e.Name, e.Tags))));
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            lines.Enqueue(state.ToString() ?? string.Empty);
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue(formatter(state, exception) + " " + exception);
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                lines.Enqueue(Describe(eventId.Name ?? "log", values));
        }

        public void Dispose()
        {
        }
    }
}
