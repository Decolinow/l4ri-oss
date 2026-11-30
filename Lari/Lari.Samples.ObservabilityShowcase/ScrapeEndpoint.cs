using Lari.AI.Observability.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Lari.Samples.ObservabilityShowcase;

/// <summary>
/// Scrape endpoint settings, with the same keys, defaults and opt-in rule as the reference API
/// (<c>Lari:Observability:Metrics:Scrape:*</c>, see <c>docs/observability/index.md</c>). The endpoint exists only when
/// <c>Lari:Observability:Enabled</c> and <c>Lari:Observability:Metrics:Scrape:Enabled</c> are both true.
/// </summary>
/// <param name="Enabled">True when the endpoint is mapped.</param>
/// <param name="Path">The route, starting with <c>/</c>.</param>
/// <param name="Port">The only local port that answers; a request that arrived on another port gets 404.</param>
public sealed record ScrapeEndpointOptions(bool Enabled, string Path, int? Port)
{
    /// <summary>The default route.</summary>
    public const string DefaultPath = "/metrics";

    /// <summary>The default: no endpoint.</summary>
    public static ScrapeEndpointOptions Disabled { get; } = new(false, DefaultPath, null);

    /// <summary>Reads the keys. An invalid path or port throws <see cref="InvalidOperationException"/> naming the key.</summary>
    public static ScrapeEndpointOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var observabilityEnabled = configuration.GetValue("Lari:Observability:Enabled", true);
        var section = configuration.GetSection("Lari:Observability:Metrics:Scrape");
        if (!observabilityEnabled || !section.GetValue<bool>("Enabled"))
        {
            return Disabled;
        }

        var path = section["Path"];
        path = string.IsNullOrWhiteSpace(path) ? DefaultPath : path.Trim();
        if (!path.StartsWith('/') || path.Length > 200 || path.Any(char.IsWhiteSpace) || path.Contains('?') || path.Contains('#'))
        {
            throw new InvalidOperationException(
                "Lari:Observability:Metrics:Scrape:Path must start with '/' and contain no whitespace, '?' or '#'.");
        }

        int? port = null;
        var portText = section["Port"];
        if (!string.IsNullOrWhiteSpace(portText))
        {
            if (!int.TryParse(portText, out var parsed) || parsed is < 1 or > 65535)
            {
                throw new InvalidOperationException(
                    "Lari:Observability:Metrics:Scrape:Port must be a port number from 1 to 65535.");
            }

            port = parsed;
        }

        return new ScrapeEndpointOptions(true, path, port);
    }
}

/// <summary>Registers and maps the Prometheus scrape endpoint, opt-in, as the reference API does.</summary>
public static class ScrapeEndpointExtensions
{
    /// <summary>Adds the Prometheus exporter to the meter provider, only when the endpoint is enabled.</summary>
    public static IServiceCollection AddShowcaseScrapeEndpoint(this IServiceCollection services, ScrapeEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Enabled)
        {
            services.ConfigureOpenTelemetryMeterProvider(meters => meters.AddPrometheusExporter());
        }

        return services;
    }

    /// <summary>
    /// Maps the endpoint when it is enabled and declares it to the observability start-up diagnostic. The endpoint is
    /// anonymous (a scraper carries no user token): keep it off any public ingress. With a port, a request that arrived on
    /// another local port gets 404, so the scrape port can stay private while the other port serves no metrics.
    /// </summary>
    public static WebApplication MapShowcaseScrapeEndpoint(this WebApplication app, ScrapeEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return app;
        }

        var builder = app.MapPrometheusScrapingEndpoint(options.Path).AllowAnonymous();
        if (options.Port is { } port)
        {
            builder.Add(endpoint =>
            {
                var inner = endpoint.RequestDelegate;
                endpoint.RequestDelegate = context =>
                {
                    if (context.Connection.LocalPort != port)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return Task.CompletedTask;
                    }

                    return inner is null ? Task.CompletedTask : inner(context);
                };
            });
        }

        app.MarkLariScrapeEndpointMapped();
        return app;
    }
}
