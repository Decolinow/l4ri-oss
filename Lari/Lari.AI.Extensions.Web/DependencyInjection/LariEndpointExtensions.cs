using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core;
using Lari.AI.Core.Observability.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Providers.Infrastructure.InMemory;
using Lari.AI.Api.Hubs;
using Lari.AI.Api.Serialization;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Service-collection and pipeline extensions that wire LARI's generic web API (controllers, run hub, exception handlers, health checks, shared middleware) into an ASP.NET Core host.</summary>
public static class LariWebExtensions
{
    /// <summary>
    /// Registers LARI's generic MVC controllers, authenticated run hub, module-gate exception
    /// handler, and ProblemDetails services. The host must register authentication/authorization,
    /// CORS and rate-limit services, plus module services and edition-specific controllers, then
    /// call <see cref="UseLariWebApi(WebApplication, bool)"/> to install the shared middleware.
    /// </summary>
    public static IMvcBuilder AddLariWebApi(this IServiceCollection services)
    {
        services.AddExceptionHandler<Lari.AI.Api.ModuleNotEnabledExceptionHandler>();
        services.AddExceptionHandler<Lari.AI.Api.ModuleNotConfiguredExceptionHandler>();
        services.AddExceptionHandler<Lari.AI.Api.BudgetExceededExceptionHandler>();
        services.AddExceptionHandler<Lari.AI.Api.AccessCacheUnavailableExceptionHandler>();
        // ExceptionHandlerMiddleware requires IProblemDetailsService, even when a typed
        // IExceptionHandler is registered and resolvable.
        services.AddProblemDetails();
        services.AddLariHealthChecks();
        services.AddLariRunHub();
        return services.AddControllers().AddLariApiControllers();
    }

    /// <summary>Registers the generic self/readiness check used by LARI health endpoints.</summary>
    public static IServiceCollection AddLariHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck(
                "self",
                () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("API is running"),
                tags: ["ready"]);

        return services;
    }

    /// <summary>
    /// Adds LARI's generic authentication, administration, tenant, module, catalog, storage,
    /// policy, RAG, pricing, budget, secret-management, external-authentication, agent-execution,
    /// session, file-upload, and approval API controllers to an MVC host.
    /// Authentication/authorization and the module registry/stores are supplied by the host.
    /// </summary>
    public static IMvcBuilder AddLariApiControllers(this IMvcBuilder mvc)
    {
        return mvc.AddApplicationPart(typeof(Lari.AI.Api.Controllers.ModulesController).Assembly)
            // The caller of a request is the user that its embeddings and supporting model calls are billed to.
            .AddMvcOptions(options => options.Filters.Add<Lari.AI.Api.Security.UsageAttributionFilter>())
            .AddJsonOptions(options => ConfigureLariJsonConverters(options.JsonSerializerOptions));
    }

    /// <summary>
    /// Registers SignalR services and the JSON protocol settings used by the LARI run hub.
    /// The host still registers authentication/authorization, CORS, and event-store services;
    /// <see cref="UseLariWebApi(WebApplication, bool)"/> installs the shared middleware.
    /// </summary>
    public static ISignalRServerBuilder AddLariRunHub(this IServiceCollection services)
    {
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddSingleton<HubAccessWatcher>(services);
        return services.AddSignalR()
            .AddJsonProtocol(options => ConfigureLariJsonConverters(options.PayloadSerializerOptions));
    }

    /// <summary>Maps the authenticated run-events and tool-approval hub.</summary>
    public static IEndpointRouteBuilder MapLariRunHub(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/hubs/lari/runs")
    {
        endpoints.MapHub<AgentRunHub>(pattern);
        return endpoints;
    }

    /// <summary>
    /// Registers LARI core services, including status, provider stores, and pricing/cost calculation.
    /// </summary>
    public static IServiceCollection AddLariWeb(this IServiceCollection services)
    {
        services.AddSingleton<IProviderStore, InMemoryProviderStore>();
        services.AddSingleton<IModuleRegistry, InMemoryModuleRegistry>();
        services.AddSingleton<ILariStatusService, DefaultLariStatusService>();
        
        services.AddLariCorePricingServices();

        return services;
    }

    /// <summary>
    /// Maps LARI infrastructure endpoints.
    /// </summary>
    public static IEndpointRouteBuilder MapLariStatus(this IEndpointRouteBuilder endpoints, string pattern = "/api/lari/status")
    {
        endpoints.MapGet(pattern, async (ILariStatusService statusService, CancellationToken ct) =>
        {
            var status = await statusService.GetStatusAsync(ct);
            return Results.Ok(status);
        })
        .WithName("GetLariStatus")
        .WithTags("Lari")
        .AllowAnonymous(); // Status can be public or auth-protected as needed

        return endpoints;
    }

    /// <summary>Maps the generic LARI controllers, status endpoint, run hub, and health probes.</summary>
    public static IEndpointRouteBuilder MapLariWebApiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapControllers();
        endpoints.MapLariStatus();
        endpoints.MapLariRunHub();
        endpoints.MapLariHealthChecks();
        return endpoints;
    }

    /// <summary>
    /// Applies the shared LARI HTTP middleware and maps the generic API endpoints.
    /// Authentication and authorization run before endpoint rate limiting so anonymous
    /// callers cannot consume a tenant/user-partitioned quota.
    /// </summary>
    /// <param name="app">The built LARI web application.</param>
    /// <param name="enableHttpsRedirection">
    /// Whether to add HTTPS redirection after CORS. The host should enable this only when the
    /// application itself has an HTTPS listener; ingress termination is independent.
    /// </param>
    public static WebApplication UseLariWebApi(
        this WebApplication app,
        bool enableHttpsRedirection = false)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseExceptionHandler();
        app.UseCors();
        if (enableHttpsRedirection)
        {
            app.UseHttpsRedirection();
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapLariWebApiEndpoints();
        return app;
    }

    /// <summary>Maps anonymous liveness, readiness, and process health endpoints.</summary>
    public static IEndpointRouteBuilder MapLariHealthChecks(this IEndpointRouteBuilder endpoints)
    {
        // A check that is tagged "status" only is a probe of the System status screen (Redis, Qdrant, Neo4j, ...): the background
        // publisher runs it, and an anonymous request here must not reach those services on every hit.
        endpoints.MapHealthChecks(
            "/health",
            new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready") || !check.Tags.Contains("status")
            }).AllowAnonymous();
        endpoints.MapHealthChecks(
            "/health/ready",
            new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("ready")
            }).AllowAnonymous();
        endpoints.MapHealthChecks(
            "/health/live",
            new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
            {
                Predicate = _ => false
            }).AllowAnonymous();

        return endpoints;
    }

    private static void ConfigureLariJsonConverters(JsonSerializerOptions options)
    {
        if (!options.Converters.Any(converter => converter is JsonStringEnumConverter))
        {
            options.Converters.Add(new JsonStringEnumConverter());
        }

        if (!options.Converters.Any(converter => converter is AgentRunIdJsonConverter))
        {
            options.Converters.Add(new AgentRunIdJsonConverter());
        }
    }
}
