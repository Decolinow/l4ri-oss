using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Lari.AI.Observability.Logging.Sinks.Loki;
using Serilog;
using Serilog.Core;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>Images of the contract stack. Defaults match the reference stack; override to test another version.</summary>
internal static class Images
{
    public static string Loki => Environment.GetEnvironmentVariable("LARI_OBS_LOKI_IMAGE") ?? "grafana/loki:3.6.11";

    public static string Tempo => Environment.GetEnvironmentVariable("LARI_OBS_TEMPO_IMAGE") ?? "grafana/tempo:2.9.0";

    public static string Alloy => Environment.GetEnvironmentVariable("LARI_OBS_ALLOY_IMAGE") ?? "grafana/alloy:v1.22.0";
}

internal static class Configs
{
    public static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Configs", name));
}

internal static class Containers
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(3);

    public static async Task<IContainer> StartLokiAsync()
    {
        var container = new ContainerBuilder(Images.Loki)
            .WithPortBinding(3100, true)
            .WithTmpfsMount("/loki")
            .WithCreateParameterModifier(p => p.User = "0")
            .WithResourceMapping(Configs.Read("loki.yaml"), "/etc/loki/loki.yaml")
            .WithCommand("-config.file=/etc/loki/loki.yaml")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(3100).ForPath("/ready")))
            .Build();
        await StartAsync(container);
        return container;
    }

    public static async Task<IContainer> StartTempoAsync()
    {
        var container = new ContainerBuilder(Images.Tempo)
            .WithPortBinding(3200, true)
            .WithPortBinding(4318, true)
            .WithTmpfsMount("/var/tempo")
            .WithCreateParameterModifier(p => p.User = "0")
            .WithResourceMapping(Configs.Read("tempo.yaml"), "/etc/tempo.yaml")
            .WithCommand("-config.file=/etc/tempo.yaml")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(3200).ForPath("/ready")))
            .Build();
        await StartAsync(container);
        return container;
    }

    private static async Task StartAsync(IContainer container)
    {
        using var timeout = new CancellationTokenSource(ReadyTimeout);
        try
        {
            await container.StartAsync(timeout.Token);
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public static Uri Base(this IContainer container, ushort containerPort) =>
        new($"http://{container.Hostname}:{container.GetMappedPublicPort(containerPort)}");
}

/// <summary>Reads the sink's own counters through a meter listener.</summary>
internal sealed class SinkCounters : IDisposable
{
    private readonly Meter _meter = new("lari-contract-" + Guid.NewGuid());
    private readonly MeterListener _listener = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _totals = [];

    public SinkCounters()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter, _meter)) listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var key = instrument.Name;
            foreach (var tag in tags)
            {
                if (tag.Key == "reason") key += ":" + tag.Value;
            }

            lock (_gate) _totals[key] = _totals.GetValueOrDefault(key) + value;
        });
        _listener.Start();
    }

    public Meter Meter => _meter;

    public long Total(string name)
    {
        lock (_gate) return _totals.GetValueOrDefault(name);
    }

    public void Dispose()
    {
        _listener.Dispose();
        _meter.Dispose();
    }
}

internal sealed record LokiLine(string Line, IReadOnlyDictionary<string, string> Labels, IReadOnlyDictionary<string, string> Metadata);

/// <summary>Minimal Loki query client, enough for the contract assertions.</summary>
internal sealed class LokiQuery(Uri baseUri, string? tenant = null) : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<bool> IsReadyAsync()
    {
        using var response = await _http.GetAsync(new Uri(baseUri, "/ready"));
        return response.IsSuccessStatusCode;
    }

    /// <summary>Polls until the selector returns at least <paramref name="expected"/> lines or the deadline passes.</summary>
    public async Task<IReadOnlyList<LokiLine>> WaitForAsync(string logql, int expected, DateTimeOffset since, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        IReadOnlyList<LokiLine> lines = [];
        while (DateTime.UtcNow < deadline)
        {
            lines = await QueryAsync(logql, since);
            if (lines.Count >= expected) return lines;
            await Task.Delay(500);
        }

        return lines;
    }

    public async Task<IReadOnlyList<LokiLine>> QueryAsync(string logql, DateTimeOffset since)
    {
        var start = (since.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;
        var uri = new Uri(baseUri, "/loki/api/v1/query_range?limit=1000&direction=forward&start=" + start
            + "&query=" + Uri.EscapeDataString(logql));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("X-Loki-Response-Encoding-Flags", "categorize-labels");
        if (!string.IsNullOrEmpty(tenant)) request.Headers.TryAddWithoutValidation("X-Scope-OrgID", tenant);

        using var response = await _http.SendAsync(request);
        if (response.StatusCode != HttpStatusCode.OK) return [];

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var lines = new List<LokiLine>();
        foreach (var stream in document.RootElement.GetProperty("data").GetProperty("result").EnumerateArray())
        {
            var labels = Flatten(stream.GetProperty("stream"));
            foreach (var value in stream.GetProperty("values").EnumerateArray())
            {
                var metadata = new Dictionary<string, string>();
                if (value.GetArrayLength() > 2 && value[2].TryGetProperty("structuredMetadata", out var structured))
                    metadata = Flatten(structured);
                lines.Add(new LokiLine(value[1].GetString() ?? string.Empty, labels, metadata));
            }
        }

        return lines;
    }

    private static Dictionary<string, string> Flatten(JsonElement element) =>
        element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);

    public void Dispose() => _http.Dispose();
}

internal static class SinkFactory
{
    public static string NewServiceName() => "lari-contract-" + Guid.NewGuid().ToString("N")[..8];

    public static Logger Logger(LokiSink sink) => new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
}
