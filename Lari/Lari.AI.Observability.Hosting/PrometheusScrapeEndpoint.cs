using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Lari.AI.Observability.Hosting;

/// <summary>
/// <see cref="IScrapeEndpointMapper"/> backed by <c>OpenTelemetry.Exporter.Prometheus.AspNetCore</c>. It is part of the
/// <c>Lari.AI.Observability.Hosting</c> package.
/// </summary>
internal sealed class PrometheusScrapeEndpointMapper : IScrapeEndpointMapper
{
    public IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, string path)
        => endpoints.MapPrometheusScrapingEndpoint(path);
}

/// <summary>Registers the Prometheus scrape endpoint of a LARI host.</summary>
public static class PrometheusScrapeEndpointExtensions
{
    /// <summary>
    /// Adds the Prometheus exporter to the meter provider and registers the mapper, only when the scrape endpoint is
    /// enabled (off by default). Does nothing otherwise, so a default host has no exporter and no endpoint.
    /// </summary>
    public static IServiceCollection AddLariApiPrometheusScrapeEndpoint(
        this IServiceCollection services, ApiScrapeEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return services;
        }

        services.ConfigureOpenTelemetryMeterProvider(meters => meters.AddPrometheusExporter());
        services.AddSingleton<IScrapeEndpointMapper, PrometheusScrapeEndpointMapper>();
        return services;
    }
}
