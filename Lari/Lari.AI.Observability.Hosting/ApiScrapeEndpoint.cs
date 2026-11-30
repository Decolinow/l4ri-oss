using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Observability.Hosting;

/// <summary>
/// Maps the metrics scrape endpoint. The exporter-specific mapping sits behind this interface (the Prometheus mapper is registered by
/// <see cref="PrometheusScrapeEndpointExtensions.AddLariApiPrometheusScrapeEndpoint"/>); a host can register
/// its own implementation that calls another exporter's mapping method and returns its convention builder.
/// </summary>
public interface IScrapeEndpointMapper
{
    /// <summary>Maps the scrape endpoint at <paramref name="path"/> and returns its convention builder.</summary>
    IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, string path);
}

/// <summary>
/// Scrape endpoint settings (<c>Lari:Observability:Metrics:Scrape:*</c>). They are read separately from
/// the shared <c>Lari:Observability:*</c> binder (<see cref="LariObservabilityOptions"/>). The endpoint is
/// opt-in twice: <c>Lari:Observability:Enabled</c> and <c>Lari:Observability:Metrics:Scrape:Enabled</c>.
/// </summary>
/// <param name="Enabled">Whether the endpoint is mapped.</param>
/// <param name="Path">Path of the endpoint, starting with <c>/</c>.</param>
/// <param name="Port">Local port the endpoint answers on; <c>null</c> for any port.</param>
public sealed record ApiScrapeEndpointOptions(bool Enabled, string Path, int? Port)
{
    /// <summary>Default path of the scrape endpoint: <c>/metrics</c>.</summary>
    public const string DefaultPath = "/metrics";

    /// <summary>The settings of a disabled endpoint.</summary>
    public static ApiScrapeEndpointOptions Disabled { get; } = new(false, DefaultPath, null);

    /// <summary>
    /// Reads the settings; the endpoint is disabled unless both <c>Lari:Observability:Enabled</c> and <c>Lari:Observability:Metrics:Scrape:Enabled</c> are true. Throws <see cref="InvalidOperationException"/> when <c>Path</c> does not start with <c>/</c>, is longer than 200 characters or contains whitespace, <c>?</c> or <c>#</c>, or when <c>Port</c> is not from 1 to 65535.
    /// </summary>
    public static ApiScrapeEndpointOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var observabilityEnabled = configuration.GetValue<bool>("Lari:Observability:Enabled");
        var section = configuration.GetSection("Lari:Observability:Metrics:Scrape");
        var scrapeEnabled = section.GetValue<bool>("Enabled");
        if (!observabilityEnabled || !scrapeEnabled)
        {
            // The endpoint exists only when observability itself is enabled by configuration.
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

        return new ApiScrapeEndpointOptions(true, path, port);
    }
}

/// <summary>Maps the metrics scrape endpoint of a LARI host.</summary>
public static class ApiScrapeEndpointExtensions
{
    /// <summary>
    /// Maps the scrape endpoint when it is enabled and declares it to the observability diagnostic. The endpoint is
    /// anonymous by design (scrapers carry no user token): keep it off the public ingress, behind a network policy or
    /// on the dedicated <c>Scrape:Port</c>. When a port is configured, a request that arrives on another local port
    /// gets 404.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The endpoint is enabled but no <see cref="IScrapeEndpointMapper"/> is registered (the host did not call
    /// <see cref="PrometheusScrapeEndpointExtensions.AddLariApiPrometheusScrapeEndpoint"/>).
    /// </exception>
    public static WebApplication MapLariApiScrapeEndpoint(this WebApplication app, ApiScrapeEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return app;
        }

        var mapper = app.Services.GetService<IScrapeEndpointMapper>()
            ?? throw new InvalidOperationException(
                "Lari:Observability:Metrics:Scrape:Enabled is true, but this host has no metrics scrape endpoint "
                + "implementation registered (IScrapeEndpointMapper). AddLariApiPrometheusScrapeEndpoint registers a Prometheus "
                + "mapper when its scrape services are added; otherwise set Lari:Observability:Metrics:Mode=otlp to push metrics, or register a mapper.");

        var builder = mapper.Map(app, options.Path).AllowAnonymous();
        if (options.Port is { } port)
        {
            // Any request that did not arrive on the dedicated local port is answered 404, so the scrape port can
            // be kept off the ingress while the API port serves no metrics.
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
