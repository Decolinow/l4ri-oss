using Microsoft.Extensions.Configuration;
using Serilog;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>Adds the direct Loki log sink to a Serilog configuration.</summary>
public static class LokiLoggingExtensions
{
    /// <summary>
    /// Adds the direct Loki sink (Path B) when <c>Logging:Loki:Url</c> is set and
    /// <c>Logging:Loki:Enabled</c> is not <c>false</c>. Returns without adding
    /// anything otherwise. A secret named by the options that cannot be resolved disables the sink with one console warning. Invalid options throw an <see cref="InvalidOperationException"/>
    /// that names the key.
    /// </summary>
    public static void AddLokiSink(
        this LoggerConfiguration loggerConfiguration,
        IConfiguration configuration,
        string? serviceName = null,
        string? environment = null,
        ILokiSecretResolver? secrets = null,
        ILokiDiagnostics? diagnostics = null)
    {
        AddLokiSink(
            loggerConfiguration,
            configuration,
            new LokiSinkDependencies { Secrets = secrets, Diagnostics = diagnostics },
            serviceName,
            environment);
    }

    /// <summary>
    /// Same as the overload without <paramref name="dependencies"/>, with the optional collaborators of the sink
    /// supplied by the caller, for example <see cref="LokiSinkDependencies.Handler"/> so a test can inject a fake
    /// HTTP handler. A missing secret resolver defaults to the configuration resolver.
    /// </summary>
    public static void AddLokiSink(
        this LoggerConfiguration loggerConfiguration,
        IConfiguration configuration,
        LokiSinkDependencies dependencies,
        string? serviceName = null,
        string? environment = null)
    {
        ArgumentNullException.ThrowIfNull(loggerConfiguration);
        ArgumentNullException.ThrowIfNull(dependencies);
        var options = LokiSinkOptions.FromConfiguration(configuration, serviceName, environment);
        if (!options.IsConfigured) return;

        dependencies.Secrets ??= new ConfigurationSecretResolver(configuration);
        var sink = LokiSink.TryCreate(options, dependencies);
        if (sink is not null) loggerConfiguration.WriteTo.Sink(sink);
    }
}
