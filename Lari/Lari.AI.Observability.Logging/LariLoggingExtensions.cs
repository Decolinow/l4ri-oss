using Lari.AI.Observability.Logging.Redaction;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Enrichers.Span;
using Serilog.Events;

namespace Lari.AI.Observability.Logging;

/// <summary>Configures Serilog logging for a Lari host.</summary>
public static class LariLoggingExtensions
{
    /// <summary>
    /// Meter that carries <c>lari.logs.redaction.failures</c>. <c>ConfigureLariObservability</c> registers it
    /// automatically; hosts that call <c>AddLariOpenTelemetry</c> directly pass it in <c>additionalMeters</c>.
    /// </summary>
    public const string RedactionMeterName = "Lari.AI.Observability.Logging";

    internal const int MaxDestructureDepth = 3;
    internal const int MaxStringLength = 8192;
    internal const int MaxCollectionCount = 100;

    internal const string ConsoleOutputTemplate =
        "[{Timestamp:HH:mm:ss} {Level:u3}] [{SourceContext}] [{TraceId} {SpanId}] {Message:lj}{NewLine}{Exception}";

    private static readonly string[] HttpClientCategories =
    [
        "Microsoft.Extensions.Http",
        "System.Net.Http",
        "System.Net.Http.HttpClient",
    ];

    /// <summary>
    /// Creates the logger from the configuration and makes it the host logger. <paramref name="configureSinks"/> adds the remote sinks.
    /// </summary>
    public static void ConfigureLariLogging(
        this WebApplicationBuilder builder,
        Action<LoggerConfiguration>? configureSinks = null)
    {
        Log.Logger = CreateLariLogger(builder.Configuration, builder.Environment.ApplicationName, configureSinks);

        builder.Host.UseSerilog();
    }

    /// <summary>
    /// Same as <see cref="ConfigureLariLogging(WebApplicationBuilder, Action{LoggerConfiguration}?)"/>, with
    /// enrichers added to the root logger so they run before redaction (a request header such as the
    /// correlation id is therefore scrubbed like any other value).
    /// </summary>
    public static void ConfigureLariLogging(
        this WebApplicationBuilder builder,
        Action<LoggerConfiguration>? configureSinks,
        Action<LoggerConfiguration> configureEnrichers)
    {
        Log.Logger = CreateLariLogger(builder.Configuration, builder.Environment.ApplicationName, configureSinks, configureEnrichers);

        builder.Host.UseSerilog();
    }
    /// <summary>
    /// Builds the LARI logger: enrichers, levels, then a redaction stage that
    /// every event passes before reaching any sink (console and the sinks added
    /// by <paramref name="configureSinks"/>). Redaction is configured by
    /// <c>Logging:Redaction:*</c> and fails fast on invalid options.
    /// <paramref name="configureEnrichers"/> runs on the root logger, before redaction.
    /// </summary>
    public static Serilog.Core.Logger CreateLariLogger(
        IConfiguration configuration,
        string applicationName,
        Action<LoggerConfiguration>? configureSinks = null,
        Action<LoggerConfiguration>? configureEnrichers = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var redactionOptions = RedactionOptions.FromConfiguration(configuration);

        // WithSpan() reads the ambient Activity.Current (the OTel SDK sets
        // it on every traced request/operation) and adds TraceId/SpanId to
        // every log event, the only link between a log line and the trace
        // it happened during, since Serilog stays the single logging
        // pipeline rather than being duplicated by a second OTel logging
        // provider.
        var loggerConfiguration = new LoggerConfiguration()
            .Enrich.FromLogContext()
            .Enrich.WithSpan()
            .Enrich.WithProperty("Application", applicationName)
            .Destructure.ToMaximumDepth(MaxDestructureDepth)
            .Destructure.ToMaximumStringLength(MaxStringLength)
            .Destructure.ToMaximumCollectionCount(MaxCollectionCount);
        configureEnrichers?.Invoke(loggerConfiguration);

        ApplyLogLevels(loggerConfiguration, configuration);
        loggerConfiguration.WriteToRedacted(
            redactionOptions,
            sinks =>
            {
                sinks.WriteTo.Console(outputTemplate: ConsoleOutputTemplate);
                configureSinks?.Invoke(sinks);
            });

        var logger = loggerConfiguration.CreateLogger();
        if (redactionOptions.HasOverrides)
        {
            logger.Warning(
                "Log redaction defaults are overridden. Enabled={RedactionEnabled} DisabledPatterns={DisabledPatterns} AllowedProperties={AllowedProperties} Justification={Justification}",
                redactionOptions.Enabled,
                redactionOptions.DisabledPatterns.ToArray(),
                redactionOptions.AllowedProperties.ToArray(),
                redactionOptions.Justification);
        }

        return logger;
    }

    /// <summary>
    /// Writes to the sinks configured by <paramref name="configureSinks"/> through the LARI redaction stage
    /// (<c>Logging:Redaction:*</c>, fail fast on invalid options). Every event is redacted before any of those
    /// sinks sees it; an event whose redaction fails is dropped and counted by
    /// <c>lari.logs.redaction.failures</c>. A host that builds its own <see cref="LoggerConfiguration"/> must
    /// use this helper: a bare configuration is unredacted and unsupported for production.
    /// </summary>
    public static LoggerConfiguration WriteToRedacted(
        this LoggerConfiguration loggerConfiguration,
        IConfiguration configuration,
        Action<LoggerConfiguration> configureSinks)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return loggerConfiguration.WriteToRedacted(RedactionOptions.FromConfiguration(configuration), configureSinks);
    }

    private static LoggerConfiguration WriteToRedacted(
        this LoggerConfiguration loggerConfiguration,
        RedactionOptions redactionOptions,
        Action<LoggerConfiguration> configureSinks)
    {
        ArgumentNullException.ThrowIfNull(loggerConfiguration);
        ArgumentNullException.ThrowIfNull(configureSinks);

        // Sinks live in an inner logger so one wrapper redacts for all of them. The outer logger filters by
        // level and enriches; the inner logger accepts everything it receives.
        var sinks = new LoggerConfiguration().MinimumLevel.Verbose();
        configureSinks(sinks);
        return loggerConfiguration.WriteTo.Sink(new RedactingSink(sinks.CreateLogger(), new LogRedactor(redactionOptions)));
    }

    // The appsettings "Logging:LogLevel" section follows the standard
    // Microsoft.Extensions.Logging schema (Default + per-category
    // overrides), not Serilog's own "Serilog" config schema, so it has to be
    // translated by hand here — Serilog.Settings.Configuration's
    // ReadFrom.Configuration() only understands the latter and would
    // silently ignore this section.
    internal static void ApplyLogLevels(LoggerConfiguration loggerConfiguration, IConfiguration configuration)
    {
        var logLevelSection = configuration.GetSection("Logging:LogLevel");

        var defaultLevel = ParseLevel(logLevelSection["Default"]) ?? LogEventLevel.Information;
        loggerConfiguration.MinimumLevel.Is(defaultLevel);

        // HttpClientFactory emits lifecycle/handler-pool diagnostics under
        // these categories. Warning is the useful operational baseline; an
        // explicit appsettings override can still enable Debug when a live
        // HTTP investigation requires it.
        foreach (var category in HttpClientCategories)
            loggerConfiguration.MinimumLevel.Override(category, LogEventLevel.Warning);

        foreach (var category in logLevelSection.GetChildren())
        {
            if (category.Key == "Default") continue;

            var overrideLevel = ParseLevel(category.Value);
            if (overrideLevel is not null)
                loggerConfiguration.MinimumLevel.Override(category.Key, overrideLevel.Value);
        }
    }

    internal static LogEventLevel? ParseLevel(string? value) => value switch
    {
        null or "" => null,
        "Trace" => LogEventLevel.Verbose,
        "Debug" => LogEventLevel.Debug,
        "Information" => LogEventLevel.Information,
        "Warning" => LogEventLevel.Warning,
        "Error" => LogEventLevel.Error,
        "Critical" => LogEventLevel.Fatal,
        "None" => LogEventLevel.Fatal,
        _ => Enum.TryParse<LogEventLevel>(value, ignoreCase: true, out var parsed) ? parsed : null
    };
}
