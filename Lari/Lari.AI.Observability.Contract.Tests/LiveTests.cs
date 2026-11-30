using System.Net;
using Lari.AI.Observability.Logging.Sinks.Loki;
using Xunit;

namespace Lari.AI.Observability.Contract.Tests;

/// <summary>
/// Opt-in tests against a real Loki and Tempo that the operator runs. They need <c>LARI_OBS_LIVE=1</c> and
/// <c>LARI_LOKI_URL</c> / <c>LARI_TEMPO_URL</c>; a test whose URL is missing is skipped. The Loki test writes three
/// log lines under a unique <c>service_name</c> (<c>lari-live-...</c>) and reads them back; the Tempo test only reads.
/// <c>LARI_LOKI_TENANT</c> sets the <c>X-Scope-OrgID</c> tenant of a multi-tenant Loki. Authenticated endpoints are
/// not covered here.
/// </summary>
[Trait("Category", ObsGate.LiveCategory)]
public class LiveTests
{
    private static Uri RequiredUrl(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        Assert.SkipUnless(Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https", $"{variable} is not set to an http(s) URL.");
        return new Uri(value!);
    }

    [LiveFact]
    public async Task LiveLoki_AcceptsTheSinkAndReturnsWhatWasPushed()
    {
        var url = RequiredUrl(ObsGate.LokiUrlVariable);
        var tenant = Environment.GetEnvironmentVariable(ObsGate.LokiTenantVariable);
        using var query = new LokiQuery(url, tenant);
        Assert.True(await query.IsReadyAsync(), "Loki answers /ready");

        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        var service = "lari-live-" + Guid.NewGuid().ToString("N")[..8];
        using var counters = new SinkCounters();
        var sink = new LokiSink(
            new LokiSinkOptions
            {
                Url = url,
                TenantId = string.IsNullOrEmpty(tenant) ? null : tenant,
                ServiceName = service,
                Environment = "live-test",
                BatchMaxWait = TimeSpan.FromMilliseconds(100),
                ShutdownTimeout = TimeSpan.FromSeconds(15),
            },
            new LokiSinkDependencies { Meter = counters.Meter });
        var logger = SinkFactory.Logger(sink);

        logger.ForContext("tenant_id", "live-tenant").Information("live contract {Index}", 1);
        logger.Warning("live contract {Index}", 2);
        logger.Error("live contract {Index}", 3);
        sink.Dispose();

        Assert.Equal(3, counters.Total("lari.logs.loki.sent"));
        Assert.Equal(0, counters.Total("lari.logs.loki.dropped"));
        var lines = await query.WaitForAsync($$"""{service_name="{{service}}"}""", 3, since, TimeSpan.FromSeconds(90));
        Assert.Equal(3, lines.Count);
    }

    [LiveFact]
    public async Task LiveTempo_IsReadyAndAnswersSearch()
    {
        var url = RequiredUrl(ObsGate.TempoUrlVariable);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        using var ready = await http.GetAsync(new Uri(url, "/ready"));
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        using var search = await http.GetAsync(new Uri(url, "/api/search?limit=1"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        Assert.Contains("traces", await search.Content.ReadAsStringAsync());
    }
}
