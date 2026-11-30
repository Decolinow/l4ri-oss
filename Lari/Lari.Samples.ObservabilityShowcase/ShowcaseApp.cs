using System.Net;
using System.Net.Sockets;
using System.Text;
using Lari.AI.Observability.Hosting;
using Lari.AI.Observability.Logging;
using Lari.AI.Observability.Logging.Redaction;
using Lari.AI.Runtime;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Events;

namespace Lari.Samples.ObservabilityShowcase;

/// <summary>Inputs of a run that a test substitutes: the environment lookup and extra configuration.</summary>
public sealed class ShowcaseSettings
{
    /// <summary>Reads an environment variable. Default: the process environment.</summary>
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>Configuration values layered over the defaults (for example <c>Logging:Redaction:*</c>).</summary>
    public IDictionary<string, string?> Configuration { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);
}

/// <summary>What a run produced, beyond the text it printed. Tests assert on it.</summary>
public sealed class ShowcaseReport
{
    /// <summary>0 on success, 1 when start-up was refused, 2 when real mode lacks its endpoint.</summary>
    public int ExitCode { get; internal set; }

    /// <summary>How each scripted run ended.</summary>
    public IReadOnlyList<WorkloadRun> Runs { get; internal set; } = [];

    /// <summary>Every span of the Lari runtime and the model client that the OpenTelemetry pipeline exported.</summary>
    public IReadOnlyList<SpanRecord> Spans { get; internal set; } = [];

    /// <summary>The Lari and model metrics by name.</summary>
    public IReadOnlyDictionary<string, MetricRecord> Metrics { get; internal set; } = new Dictionary<string, MetricRecord>();

    /// <summary>Every log event, after redaction, as the sinks received it.</summary>
    public IReadOnlyList<LogRecord> Logs { get; internal set; } = [];

    /// <summary>What the Serilog console sink of the host wrote (the process console is diverted to this during the run).</summary>
    public string ConsoleOutput { get; internal set; } = string.Empty;

    /// <summary>The scrape body when the endpoint was enabled, otherwise <c>null</c>.</summary>
    public string? ScrapeBody { get; internal set; }

    /// <summary>The HTTP status of the scrape path on the scrape port, on the other port and of an unknown path (when enabled).</summary>
    public IReadOnlyList<int> ScrapeStatuses { get; internal set; } = [];

    /// <summary>The message of the start-up refusal, when there was one.</summary>
    public string? RefusalMessage { get; internal set; }
}

/// <summary>The observability showcase: composes the host, runs the workload and prints what each signal shows.</summary>
public static class ShowcaseApp
{
    /// <summary>An extra activity source and meter the sample also listens to (the runtime itself reports under the Lari service name).</summary>
    public const string ModelTelemetryName = "Lari.Samples.ObservabilityShowcase.Models";

    /// <summary>The variable that carries the OTLP endpoint in real mode. It has no default.</summary>
    public const string OtlpEndpointVariable = "LARI_SAMPLE_OTLP_ENDPOINT";

    /// <summary>The optional OTLP protocol in real mode: <c>grpc</c> (default) or <c>http/protobuf</c>.</summary>
    public const string OtlpProtocolVariable = "LARI_SAMPLE_OTLP_PROTOCOL";

    private const string ServiceName = "lari-observability-showcase";

    /// <summary>Runs the sample. <paramref name="args"/> may contain <c>--json</c>, <c>--scrape</c> and <c>--hold</c>.</summary>
    public static async Task<ShowcaseReport> RunAsync(
        string[] args,
        TextWriter output,
        ShowcaseSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        settings ??= new ShowcaseSettings();
        var report = new ShowcaseReport();
        var console = new SampleConsole(args, output);
        var mode = SampleMode.FromEnvironment(settings.Environment);
        console.Banner("Observability showcase", mode);

        var scrape = args.Contains("--scrape", StringComparer.Ordinal);
        var hold = args.Contains("--hold", StringComparer.Ordinal) || mode.IsReal;
        string? otlpEndpoint = null;
        if (mode.IsReal)
        {
            // Real mode sends telemetry out of the process, so it needs an endpoint with no built-in default.
            otlpEndpoint = settings.Environment(OtlpEndpointVariable);
            if (string.IsNullOrWhiteSpace(otlpEndpoint))
            {
                console.Line($"Refusing to send OTLP: set {OtlpEndpointVariable} to the endpoint of your collector.");
                report.ExitCode = 2;
                return report;
            }

            if (scrape)
            {
                console.Line("Refusing --scrape in real mode: real mode pushes metrics over OTLP, and one metric path is allowed.");
                report.ExitCode = 2;
                return report;
            }

            console.Line("Real mode: logs, traces and metrics of this run are sent to the endpoint you set.");
            console.Line("The workload is still scripted (no model call, no cost); the logs carry synthetic personal-data patterns, masked before export.");
        }

        var recorders = new Recorders();
        var consoleCapture = new StringWriter();
        var previousConsole = Console.Out;
        if (!mode.IsReal)
        {
            // The host always writes a console sink; keep it off the terminal so the printed report stays stable.
            Console.SetOut(consoleCapture);
        }

        WebApplication? app = null;
        try
        {
            console.Step("Start the host");
            var scrapePort = scrape ? FreeLoopbackPort() : (int?)null;
            try
            {
                app = BuildHost(settings, recorders, otlpEndpoint, scrapePort, mode.IsReal, console);
                await app.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // Redaction and OTLP options fail fast with a message that names the key, never a value.
                report.RefusalMessage = ex.Message;
                report.ExitCode = 1;
                console.Line($"Start-up refused: {ex.Message}");
                return report;
            }

            var tracer = app.Services.GetRequiredService<TracerProvider>();
            var meter = app.Services.GetRequiredService<MeterProvider>();
            var resource = tracer.GetResource().Attributes.ToDictionary(pair => pair.Key, pair => pair.Value?.ToString() ?? string.Empty);
            console.Line($"service.name: {resource.GetValueOrDefault("service.name")}");
            console.Line($"deployment.environment: {resource.GetValueOrDefault("deployment.environment")}");
            console.Line(mode.IsReal
                ? "Log path: OTLP (Path A). Metrics: OTLP push. Traces: OTLP."
                : "Log path: console only (no OTLP or Loki endpoint is configured). Traces and metrics: in-memory exporters of this sample.");
            console.Line(scrape
                ? "Scrape endpoint: on, opt-in, on its own port (anonymous: keep it off any public ingress)."
                : "Scrape endpoint: off (the default).");
            console.Line("Trace sampling: 100 percent (Lari:Observability:Traces:SamplingRatio, default 1).");

            console.Step("Run the scripted workload");
            var workload = new ShowcaseWorkload(app.Services, app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>());
            var runbook = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "data", "runbook.md"), cancellationToken).ConfigureAwait(false);
            var agents = await workload.PrepareAsync(runbook, cancellationToken).ConfigureAwait(false);
            var runs = new List<WorkloadRun>
            {
                await workload.RunAsync(agents[ShowcaseWorkload.DeskAgent], "The export queue is backed up. What do I do?", cancellationToken).ConfigureAwait(false),
                await workload.RunAsync(agents[ShowcaseWorkload.TriageAgent], "Please route the queue backlog question.", cancellationToken).ConfigureAwait(false),
                await workload.RunAsync(agents[ShowcaseWorkload.FaultyAgent], "Call the flaky upstream.", cancellationToken).ConfigureAwait(false),
            };
            report.Runs = runs;
            foreach (var run in runs)
            {
                console.Line($"Run {run.Agent}: {(run.Completed ? "completed" : run.Failed ? "failed" : "unfinished")}");
            }

            workload.LogSensitiveValues();
            workload.LogUnredactableEvent("canary-" + SyntheticSecrets.ApiKey);
            tracer.ForceFlush(10_000);
            meter.ForceFlush(10_000);

            PrintSpans(console, recorders.Spans.Spans);
            PrintMetrics(console, recorders.Metrics.Metrics);
            PrintLogs(console, recorders.Logs.Events, recorders.Spans.Spans);
            PrintRedactionFailure(console, recorders.Metrics.Metrics, recorders.Logs.Events);
            PrintRedactionGuard(console);

            if (scrape)
            {
                await PrintScrapeAsync(console, report, app, scrapePort!.Value, cancellationToken).ConfigureAwait(false);
            }

            report.Spans = recorders.Spans.Spans;
            report.Metrics = recorders.Metrics.Metrics;
            report.Logs = recorders.Logs.Events;

            if (hold)
            {
                console.Line();
                console.Line("Holding the host open. Press Ctrl+C to stop.");
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown.
                }
            }

            console.WriteResults();
            return report;
        }
        finally
        {
            if (app is not null)
            {
                await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
                await app.DisposeAsync().ConfigureAwait(false);
            }

            await Log.CloseAndFlushAsync().ConfigureAwait(false);
            if (!mode.IsReal)
            {
                Console.SetOut(previousConsole);
            }

            report.ConsoleOutput = consoleCapture.ToString();
        }
    }

    private static WebApplication BuildHost(
        ShowcaseSettings settings,
        Recorders recorders,
        string? otlpEndpoint,
        int? scrapePort,
        bool real,
        SampleConsole console)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = ServiceName });
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Lari:Observability:ServiceName"] = ServiceName,
            ["Lari:Observability:ServiceVersion"] = "0.1.0-sample",
            ["Lari:Observability:Environment"] = "sample",
        };
        if (real)
        {
            values["Lari:Observability:Otlp:Endpoint"] = otlpEndpoint;
            values["Lari:Observability:Otlp:Protocol"] = settings.Environment(OtlpProtocolVariable) is { Length: > 0 } protocol ? protocol : "grpc";
            values["Lari:Observability:Metrics:Mode"] = "otlp";
        }

        if (scrapePort is { } port)
        {
            values["Lari:Observability:Metrics:Scrape:Enabled"] = "true";
            values["Lari:Observability:Metrics:Scrape:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        foreach (var pair in settings.Configuration)
        {
            values[pair.Key] = pair.Value;
        }

        builder.Configuration.AddInMemoryCollection(values);
        var scrapeOptions = ScrapeEndpointOptions.FromConfiguration(builder.Configuration);
        builder.WebHost.UseUrls(scrapeOptions.Enabled && scrapeOptions.Port is { } p
            ? $"http://127.0.0.1:0;http://127.0.0.1:{p}"
            : "http://127.0.0.1:0");

        builder.ConfigureLariObservability(
            sinks => sinks.WriteTo.Sink(recorders.Logs),
            [LariDiagnostics.ServiceName, ModelTelemetryName],
            [LariDiagnostics.ServiceName, ModelTelemetryName]);

        // The in-memory exporters join the tracer and meter providers that ConfigureLariObservability registered.
        builder.Services.ConfigureOpenTelemetryTracerProvider(tracing =>
            tracing.AddProcessor(new SimpleActivityExportProcessor(recorders.Spans)));
        builder.Services.ConfigureOpenTelemetryMeterProvider(metrics =>
            metrics.AddReader(new PeriodicExportingMetricReader(recorders.Metrics, exportIntervalMilliseconds: 3_600_000)));
        builder.Services.AddShowcaseScrapeEndpoint(scrapeOptions);

        // The runtime emits the AgentRun, ToolCall, AgentDelegation and `chat <model>` spans and the lari.model.* metrics
        // itself, without prompts or answers, so the chat client is not wrapped with UseOpenTelemetry (each call would count twice).
        var scripted = new ScriptedChatClient();
        ShowcaseWorkload.ScriptModel(scripted);
        builder.Services.AddLariSampleHost(new SampleOptions { ChatClient = scripted });

        var app = builder.Build();
        app.MapShowcaseScrapeEndpoint(scrapeOptions);
        _ = console;
        return app;
    }

    private static void PrintSpans(SampleConsole console, IReadOnlyList<SpanRecord> allSpans)
    {
        console.Step("Span trees (one trace per run)");
        var spans = allSpans.Where(span => span.Source is LariDiagnostics.ServiceName or ModelTelemetryName).ToList();
        var byParent = spans.Where(span => span.ParentSpanId is not null).ToLookup(span => span.ParentSpanId!);
        var ids = spans.Select(span => span.SpanId).ToHashSet(StringComparer.Ordinal);
        var roots = spans.Where(span => span.ParentSpanId is null || !ids.Contains(span.ParentSpanId)).OrderBy(span => span.StartTicks).ToList();
        foreach (var root in roots)
        {
            Walk(console, root, byParent, 0);
        }

        console.Result("spans", spans.Select(span => span.Name + " " + span.Label).Order(StringComparer.Ordinal).ToList());
    }

    private static void Walk(SampleConsole console, SpanRecord span, ILookup<string, SpanRecord> byParent, int depth)
    {
        var label = span.Label.Length == 0 ? span.Name : $"{span.Name} {span.Label}";
        console.Line($"{new string(' ', depth * 2)}{label}{(span.IsError ? " [error]" : string.Empty)}");
        // Children end before their parent and are exported first; print them in the order they started.
        foreach (var child in byParent[span.SpanId].OrderBy(c => c.StartTicks))
        {
            Walk(console, child, byParent, depth + 1);
        }
    }

    private static void PrintMetrics(SampleConsole console, IReadOnlyDictionary<string, MetricRecord> metrics)
    {
        console.Step("Metrics emitted by the run");
        var shown = metrics.Values
            .Where(metric => metric.Name.StartsWith("lari.", StringComparison.Ordinal) || metric.Name.StartsWith("gen_ai.", StringComparison.Ordinal))
            .OrderBy(metric => metric.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var metric in shown)
        {
            console.Line($"{metric.Name} [{metric.Kind}] total={metric.Total:0.##}");
        }

        console.Line("Other instrumentation metrics (ASP.NET Core, HttpClient, .NET runtime) are exported too and not listed.");
        console.Result("metrics", shown.Select(metric => metric.Name).ToList());
        if (metrics.TryGetValue("lari.agent.run_outcomes", out var outcomes))
        {
            console.Line("lari.agent.run_outcomes points:");
            foreach (var point in outcomes.Points)
            {
                console.Line($"  {point}");
            }
        }
    }

    private static void PrintLogs(SampleConsole console, IReadOnlyList<LogRecord> logs, IReadOnlyList<SpanRecord> spans)
    {
        console.Step("Redacted log lines of the sample");
        var own = logs.Where(log => log.SourceContext == ShowcaseWorkload.LogCategory).ToList();
        foreach (var log in own)
        {
            console.Line($"[{LevelText(log.Level)}] {log.Message}");
        }

        var traced = logs.Count(log => log.TraceId is not null && spans.Any(span => span.TraceId == log.TraceId && span.Name == "ToolCall"));
        console.Line($"Log events that carry the trace id of a run: {(traced > 0 ? "yes" : "no")} (the lookup line above was written inside a ToolCall span).");
        console.Result("logs", own.Select(log => log.Message).ToList());
    }

    private static void PrintRedactionFailure(SampleConsole console, IReadOnlyDictionary<string, MetricRecord> metrics, IReadOnlyList<LogRecord> logs)
    {
        console.Step("Redaction failure");
        var counter = metrics.GetValueOrDefault("lari.logs.redaction.failures");
        console.Line($"lari.logs.redaction.failures = {counter?.Total ?? 0:0}");
        foreach (var point in counter?.Points ?? [])
        {
            console.Line($"  {point}");
        }

        var leaked = logs.Any(log => log.Message.Contains("canary-", StringComparison.Ordinal) || log.Properties.Values.Any(v => v.Contains("canary-", StringComparison.Ordinal)));
        console.Line($"The event reached a sink: {(leaked ? "yes" : "no")} (it was dropped, never forwarded unredacted).");
    }

    private static void PrintRedactionGuard(SampleConsole console)
    {
        console.Step("Redaction guard");
        var relaxed = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:Redaction:DisabledPatterns"] = "email" })
            .Build();
        try
        {
            RedactionOptions.FromConfiguration(relaxed);
            console.Line("Relaxed redaction without a justification: accepted (unexpected).");
        }
        catch (InvalidOperationException ex)
        {
            console.Line($"Relaxed redaction without a justification is refused: {ex.Message}");
        }

        var justified = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:Redaction:DisabledPatterns"] = "email",
                ["Logging:Redaction:Justification"] = "Synthetic demonstration only.",
            })
            .Build();
        var options = RedactionOptions.FromConfiguration(justified);
        console.Line($"With a justification the override is accepted and logged as a warning at start-up (HasOverrides={options.HasOverrides}).");
    }

    private static async Task PrintScrapeAsync(SampleConsole console, ShowcaseReport report, WebApplication app, int scrapePort, CancellationToken cancellationToken)
    {
        console.Step("Scrape endpoint");
        var addresses = app.Urls.Select(url => new Uri(url)).ToList();
        var apiPort = addresses.First(uri => uri.Port != scrapePort).Port;
        using var http = new HttpClient();
        var scrapeResponse = await http.GetAsync($"http://127.0.0.1:{scrapePort}/metrics", cancellationToken).ConfigureAwait(false);
        var otherPort = await http.GetAsync($"http://127.0.0.1:{apiPort}/metrics", cancellationToken).ConfigureAwait(false);
        var unknown = await http.GetAsync($"http://127.0.0.1:{scrapePort}/not-metrics", cancellationToken).ConfigureAwait(false);
        report.ScrapeBody = await scrapeResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        report.ScrapeStatuses = [(int)scrapeResponse.StatusCode, (int)otherPort.StatusCode, (int)unknown.StatusCode];
        console.Line($"GET /metrics on the scrape port: {(int)scrapeResponse.StatusCode}");
        console.Line($"GET /metrics on the other port: {(int)otherPort.StatusCode}");
        console.Line($"GET an unknown path on the scrape port: {(int)unknown.StatusCode}");
        var families = report.ScrapeBody.Split('\n')
            .Where(line => line.StartsWith("# TYPE lari_", StringComparison.Ordinal))
            .Select(line => line.Split(' ')[2])
            .Order(StringComparer.Ordinal)
            .ToList();
        console.Line("Lari metric families in the body: " + string.Join(", ", families));
        console.Result("scrapeFamilies", families);
    }

    private static string LevelText(LogEventLevel level) => level switch
    {
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        LogEventLevel.Fatal => "FTL",
        LogEventLevel.Debug => "DBG",
        _ => "VRB",
    };

    private static int FreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class Recorders
    {
        public SpanRecorder Spans { get; } = new();

        public MetricRecorder Metrics { get; } = new();

        public LogRecorder Logs { get; } = new();
    }
}
