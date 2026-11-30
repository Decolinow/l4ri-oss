using System.Text.Json;
using Lari.Samples.ObservabilityShowcase;
using Microsoft.Extensions.Configuration;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace Lari.Samples.ObservabilityShowcase.Tests;

/// <summary>
/// Runs the showcase end to end, offline, a few times, and asserts what each signal shows. The host composes the
/// process-wide Serilog logger and diverts the process console while it runs, so the tests do not run in parallel.
/// </summary>
public sealed class ShowcaseFixture : IAsyncLifetime
{
    public ShowcaseReport Default { get; private set; } = new();

    public string DefaultOutput { get; private set; } = string.Empty;

    public string SecondOutput { get; private set; } = string.Empty;

    public ShowcaseReport Scrape { get; private set; } = new();

    public string ScrapeOutput { get; private set; } = string.Empty;

    public static ShowcaseSettings Offline() => new() { Environment = _ => null };

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var first = new StringWriter();
        Default = await ShowcaseApp.RunAsync([], first, Offline(), token);
        DefaultOutput = first.ToString();

        var second = new StringWriter();
        await ShowcaseApp.RunAsync([], second, Offline(), token);
        SecondOutput = second.ToString();

        var scrape = new StringWriter();
        Scrape = await ShowcaseApp.RunAsync(["--scrape"], scrape, Offline(), token);
        ScrapeOutput = scrape.ToString();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class ShowcaseTests(ShowcaseFixture fixture) : IClassFixture<ShowcaseFixture>
{
    [Fact(Timeout = 120000)]
    public void The_offline_run_prints_a_span_tree_per_run_with_model_tool_and_delegation_spans()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var report = fixture.Default;

        Assert.Equal(0, report.ExitCode);
        Assert.Contains("Mode: offline", fixture.DefaultOutput);
        Assert.Contains("== Step 3: Span trees (one trace per run)", fixture.DefaultOutput);
        Assert.Contains("AgentRun lari.agent.name=support-desk", fixture.DefaultOutput);
        Assert.DoesNotContain("showcase.run", fixture.DefaultOutput);
        Assert.Equal(["completed", "completed", "failed"], report.Runs.Select(run => run.Completed ? "completed" : run.Failed ? "failed" : "unfinished"));

        // One trace per run, rooted at the run's own AgentRun span: the sample opens no span of its own.
        var traces = report.Spans.GroupBy(span => span.TraceId).ToList();
        Assert.Equal(3, traces.Count);
        Assert.All(traces, trace =>
        {
            var root = Assert.Single(trace, span => span.ParentSpanId is null);
            Assert.Equal("AgentRun", root.Name);
        });

        var spans = report.Spans;
        Assert.Equal(4, spans.Count(span => span.Name == "AgentRun"));              // desk, triage, its specialist, the failing run
        Assert.Contains(spans, span => span.Name == "ToolCall" && span.Label.Contains("lookup_runbook", StringComparison.Ordinal));
        Assert.Contains(spans, span => span.Name.StartsWith("chat", StringComparison.Ordinal) && !span.IsError);        // model spans, from the runtime
        Assert.Contains(spans, span => span.Name.StartsWith("chat", StringComparison.Ordinal) && span.IsError);         // the model call that failed
        var triage = spans.Single(span => span.Name == "AgentRun" && span.Label.Contains("triage-desk", StringComparison.Ordinal));
        var specialist = spans.Single(span => span.Name == "AgentRun" && span.Label.Contains("runbook-specialist", StringComparison.Ordinal));
        Assert.Equal(triage.TraceId, specialist.TraceId);                            // the delegated run is in the parent's trace

        // The tree: the tool call and the delegation are under the run, the specialist's run is under the delegation,
        // and every model call is under the run that made it.
        var lookup = spans.Single(span => span.Name == "ToolCall");
        var desk = spans.Single(span => span.Name == "AgentRun" && span.Label.Contains("support-desk", StringComparison.Ordinal));
        Assert.Equal(desk.SpanId, lookup.ParentSpanId);
        var delegation = spans.Single(span => span.Name == "AgentDelegation");
        Assert.Equal(triage.SpanId, delegation.ParentSpanId);
        Assert.Equal(delegation.SpanId, specialist.ParentSpanId);
        var runIds = spans.Where(span => span.Name == "AgentRun").Select(span => span.SpanId).ToHashSet(StringComparer.Ordinal);
        Assert.All(
            spans.Where(span => span.Name.StartsWith("chat", StringComparison.Ordinal)),
            span => Assert.Contains(span.ParentSpanId!, runIds));
    }

    [Fact(Timeout = 120000)]
    public void The_offline_run_lists_the_metrics_the_runtime_and_the_model_calls_emit()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var metrics = fixture.Default.Metrics;

        foreach (var name in new[] { "lari.agent.runs", "lari.agent.run_outcomes", "lari.agent.run_duration", "lari.tool.invocations", "lari.logs.redaction.failures" })
        {
            Assert.True(metrics.ContainsKey(name), $"missing metric {name}");
            Assert.Contains(name, fixture.DefaultOutput);
        }

        Assert.Equal(4, metrics["lari.agent.runs"].Total);
        Assert.Equal(1, metrics["lari.tool.invocations"].Total);
        Assert.Contains(metrics["lari.agent.run_outcomes"].Points, point => point.StartsWith("agent=flaky-upstream,status=failed", StringComparison.Ordinal));
        Assert.Contains(metrics.Keys, name => name.StartsWith("lari.model.", StringComparison.Ordinal));
    }

    [Fact(Timeout = 120000)]
    public void Every_injected_secret_and_personal_data_pattern_is_masked_everywhere_the_run_wrote()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var report = fixture.Default;
        var written = new List<string>
        {
            fixture.DefaultOutput,
            report.ConsoleOutput,
            fixture.ScrapeOutput,
            report.Scrape(),
        };
        written.AddRange(report.Logs.Select(log => log.Message));
        written.AddRange(report.Logs.SelectMany(log => log.Properties.Values));
        written.AddRange(report.Logs.Select(log => log.Exception));

        foreach (var secret in SyntheticSecrets.All)
        {
            Assert.DoesNotContain(written, text => text.Contains(secret, StringComparison.Ordinal));
        }

        Assert.Contains("[redacted:email]", fixture.DefaultOutput);
        Assert.Contains("[redacted:cpf]", fixture.DefaultOutput);
        Assert.Contains("[redacted:cnpj]", fixture.DefaultOutput);
        Assert.Contains("[redacted:phone]", fixture.DefaultOutput);
        Assert.Contains("Password=[redacted]", fixture.DefaultOutput);

        // The host's own console sink saw only redacted text, and it did write the events.
        Assert.Contains("[redacted", report.ConsoleOutput);
        Assert.DoesNotContain("canary-", report.ConsoleOutput);
    }

    [Fact(Timeout = 120000)]
    public void A_log_written_inside_a_tool_call_carries_the_trace_id_of_its_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var report = fixture.Default;
        var lookup = report.Logs.Single(log => log.Message.StartsWith("Runbook lookup", StringComparison.Ordinal));

        Assert.NotNull(lookup.TraceId);
        Assert.Contains(report.Spans, span => span.TraceId == lookup.TraceId && span.Name == "ToolCall");
    }

    [Fact(Timeout = 120000)]
    public void A_redaction_failure_drops_the_event_and_counts_it_without_leaking_the_original()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var report = fixture.Default;
        var failures = report.Metrics["lari.logs.redaction.failures"];

        Assert.Equal(1, failures.Total);
        Assert.Equal(["exception.type=RedactionProbeException 1"], failures.Points);
        Assert.DoesNotContain(report.Logs, log => log.Message.Contains("canary", StringComparison.Ordinal));
        Assert.DoesNotContain("canary-", report.ConsoleOutput);
        Assert.DoesNotContain("canary-", fixture.DefaultOutput);
        Assert.Contains("The event reached a sink: no", fixture.DefaultOutput);
    }

    [Fact(Timeout = 120000)]
    public void The_report_is_the_same_on_two_runs()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(fixture.DefaultOutput, fixture.SecondOutput);
    }

    [Fact(Timeout = 120000)]
    public void The_scrape_endpoint_is_off_by_default_and_on_with_its_opt_in_on_its_own_port_without_content()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Null(fixture.Default.ScrapeBody);
        Assert.Contains("Scrape endpoint: off (the default).", fixture.DefaultOutput);

        var scrape = fixture.Scrape;
        Assert.Equal([200, 404, 404], scrape.ScrapeStatuses);   // scrape port, the other port, an unknown path
        Assert.NotNull(scrape.ScrapeBody);
        Assert.Contains("lari_agent_runs_total", scrape.ScrapeBody);
        Assert.Contains("lari_tool_invocations_total", scrape.ScrapeBody);
        foreach (var content in SyntheticSecrets.All.Concat(["queue backlog", "export queue", "dead-letter"]))
        {
            Assert.DoesNotContain(content, scrape.ScrapeBody, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 120000)]
    public void The_scrape_options_need_both_opt_ins_and_reject_a_bad_path_or_port()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        static ScrapeEndpointOptions Read(params (string Key, string? Value)[] values) =>
            ScrapeEndpointOptions.FromConfiguration(new ConfigurationBuilder()
                .AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value))
                .Build());

        Assert.False(Read().Enabled);
        Assert.False(Read(("Lari:Observability:Metrics:Scrape:Enabled", "true"), ("Lari:Observability:Enabled", "false")).Enabled);
        Assert.False(Read(("Lari:Observability:Metrics:Scrape:Enabled", "false")).Enabled);
        var on = Read(("Lari:Observability:Metrics:Scrape:Enabled", "true"), ("Lari:Observability:Metrics:Scrape:Port", "9464"));
        Assert.Equal(new ScrapeEndpointOptions(true, "/metrics", 9464), on);
        var badPath = Assert.Throws<InvalidOperationException>(() =>
            Read(("Lari:Observability:Metrics:Scrape:Enabled", "true"), ("Lari:Observability:Metrics:Scrape:Path", "metrics")));
        Assert.Contains("Lari:Observability:Metrics:Scrape:Path", badPath.Message);
        var badPort = Assert.Throws<InvalidOperationException>(() =>
            Read(("Lari:Observability:Metrics:Scrape:Enabled", "true"), ("Lari:Observability:Metrics:Scrape:Port", "70000")));
        Assert.Contains("Lari:Observability:Metrics:Scrape:Port", badPort.Message);
    }

    [Fact(Timeout = 120000)]
    public async Task Relaxed_redaction_without_a_justification_fails_start_up_with_the_documented_message()
    {
        var settings = ShowcaseFixture.Offline();
        settings.Configuration["Logging:Redaction:DisabledPatterns"] = "email";
        var output = new StringWriter();

        var report = await ShowcaseApp.RunAsync([], output, settings, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.ExitCode);
        Assert.Empty(report.Runs);
        Assert.Contains("Logging:Redaction:Justification is required", report.RefusalMessage);
        Assert.Contains("Start-up refused:", output.ToString());
        Assert.Contains("Relaxed redaction without a justification is refused:", fixture.DefaultOutput);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_refuses_to_send_otlp_without_an_endpoint_and_offline_ignores_the_variable()
    {
        var real = new ShowcaseSettings
        {
            Environment = name => name == "LARI_SAMPLE_MODE" ? "real" : null,
        };
        var realOutput = new StringWriter();
        var refused = await ShowcaseApp.RunAsync([], realOutput, real, TestContext.Current.CancellationToken);

        Assert.Equal(2, refused.ExitCode);
        Assert.Empty(refused.Runs);
        Assert.Contains("Refusing to send OTLP: set LARI_SAMPLE_OTLP_ENDPOINT", realOutput.ToString());

        var realScrape = new ShowcaseSettings
        {
            Environment = name => name switch
            {
                "LARI_SAMPLE_MODE" => "real",
                "LARI_SAMPLE_OTLP_ENDPOINT" => "http://collector.invalid:4317",
                _ => null,
            },
        };
        var scrapeOutput = new StringWriter();
        var refusedScrape = await ShowcaseApp.RunAsync(["--scrape"], scrapeOutput, realScrape, TestContext.Current.CancellationToken);
        Assert.Equal(2, refusedScrape.ExitCode);
        Assert.Contains("Refusing --scrape in real mode", scrapeOutput.ToString());

        // Offline mode never reads the endpoint: the default run above never used one (it ran with no variables at all).
        Assert.Contains("Log path: console only", fixture.DefaultOutput);
    }

    [Fact(Timeout = 120000)]
    public void The_compose_file_has_no_default_secret_and_the_dashboard_is_valid_json()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var folder = Path.Combine(AppContext.BaseDirectory, "observability");
        var compose = File.ReadAllText(Path.Combine(folder, "compose.yaml"));

        Assert.Contains("${GRAFANA_ADMIN_PASSWORD:?", compose);
        Assert.Contains("${LARI_LGTM_IMAGE:?", compose);
        Assert.DoesNotContain("GRAFANA_ADMIN_PASSWORD:-", compose);
        Assert.DoesNotContain("LARI_LGTM_IMAGE:-", compose);
        foreach (var line in compose.Split('\n').Where(line => line.Contains("- \"", StringComparison.Ordinal) && line.Contains(':', StringComparison.Ordinal)))
        {
            Assert.Contains("127.0.0" + ".1:", line);   // every published port is bound to loopback
        }

        using var dashboard = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "dashboards", "lari-showcase.json")));
        var titles = dashboard.RootElement.GetProperty("panels").EnumerateArray().Select(panel => panel.GetProperty("title").GetString()).ToList();
        Assert.Contains("Redaction failures", titles);
        Assert.Contains("Tool calls (per minute)", titles);
    }
}

internal static class ReportExtensions
{
    /// <summary>The scrape body of a run, or an empty string when the endpoint was off.</summary>
    public static string Scrape(this ShowcaseReport report) => report.ScrapeBody ?? string.Empty;
}
