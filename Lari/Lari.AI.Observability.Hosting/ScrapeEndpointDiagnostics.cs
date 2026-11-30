using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Lari.AI.Observability.OpenTelemetry;

namespace Lari.AI.Observability.Hosting;

/// <summary>
/// Records that the host maps a metrics scrape endpoint (for example a Prometheus endpoint). In the default
/// <c>scrape</c> metrics mode no OTLP metric exporter exists, so a host that maps nothing silently loses all
/// metrics; the startup diagnostic reads this marker to tell the two cases apart.
/// </summary>
public sealed class LariScrapeEndpointMarker
{
    private volatile bool _mapped;

    /// <summary>True once the host called <see cref="MarkMapped"/>.</summary>
    public bool IsMapped => _mapped;

    /// <summary>Declares that the host maps a scrape endpoint.</summary>
    public void MarkMapped() => _mapped = true;
}

/// <summary>Lets a host declare that it maps a metrics scrape endpoint.</summary>
public static class LariScrapeEndpointExtensions
{
    /// <summary>
    /// Tells the observability diagnostic that this host maps a metrics scrape endpoint. Call it where the
    /// endpoint is registered (before or after <c>ConfigureLariObservability</c>). <c>MapLariApiScrapeEndpoint</c> calls it for the
    /// Prometheus endpoint it maps.
    /// </summary>
    public static IServiceCollection MarkLariScrapeEndpointMapped(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        GetOrAdd(services).MarkMapped();
        return services;
    }

    /// <summary>Same as the service collection overload, for a host that maps the endpoint after it was built.</summary>
    public static IHost MarkLariScrapeEndpointMapped(this IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        host.Services.GetRequiredService<LariScrapeEndpointMarker>().MarkMapped();
        return host;
    }

    internal static LariScrapeEndpointMarker GetOrAdd(IServiceCollection services)
    {
        var existing = services
            .FirstOrDefault(static d => d.ServiceType == typeof(LariScrapeEndpointMarker) && d.ImplementationInstance is not null)
            ?.ImplementationInstance as LariScrapeEndpointMarker;
        if (existing is not null) return existing;

        var marker = new LariScrapeEndpointMarker();
        services.AddSingleton(marker);
        return marker;
    }
}

/// <summary>
/// At startup, warns once (or fails fast when <see cref="LariObservabilityOptions.RequireScrapeEndpoint"/> is set)
/// when the metrics mode is <c>scrape</c> and the host declared no scrape endpoint.
/// </summary>
internal sealed class ScrapeEndpointDiagnostic(
    LariObservabilityOptions options,
    LariScrapeEndpointMarker marker,
    ILogger<ScrapeEndpointDiagnostic> logger) : IHostedService
{
    internal const string MissingMessage =
        "Lari:Observability:Metrics:Mode is 'scrape' (the default) but the host has not declared a metrics scrape endpoint, " +
        "so metrics are not exported anywhere. Map a scrape endpoint and call MarkLariScrapeEndpointMapped(), " +
        "or set Lari:Observability:Metrics:Mode=otlp to push metrics.";

    internal bool IsMissing =>
        options.Enabled
        && options.MetricsMode == LariMetricsMode.Scrape
        && !options.ScrapeEndpointEnabled
        && !marker.IsMapped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsMissing) return Task.CompletedTask;

        if (options.RequireScrapeEndpoint)
        {
            throw new InvalidOperationException(
                MissingMessage + " Lari:Observability:Metrics:RequireScrapeEndpoint is true, so startup is refused.");
        }

        logger.LogWarning("{Message}", MissingMessage);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
