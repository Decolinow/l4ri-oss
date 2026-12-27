using Lari.AI.Core.Status.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Neo4j.Driver;
using Qdrant.Client;
using StackExchange.Redis;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Registers the probes of the System status screen. Every check here is tagged <c>status</c> only: the background publisher runs
/// it, readiness never does, and the anonymous <c>/health</c> skips it. A check is registered only when its dependency is
/// configured (no connection string, no URL: no row). The names are fixed and the dependency of each is the host-default instance;
/// a tenant that binds its own Qdrant or Neo4j through module parameters is not probed.
/// </summary>
public static class StatusHealthRegistration
{
    internal const string Redis = "redis";
    internal const string Qdrant = "qdrant";
    internal const string Neo4j = "neo4j";
    internal const string Storage = "storage";
    internal const string Loki = "loki";
    internal const string Prometheus = "prometheus";

    private static readonly string[] StatusTag = [Lari.AI.Extensions.Web.Status.StatusProbeTracker.Tag];

    /// <summary>
    /// Adds the probes of the status screen for every dependency the configuration names: <c>ConnectionStrings:Redis</c>, <c>Modules:qdrant:Host</c>
    /// or <c>ConnectionStrings:Qdrant</c>, <c>Modules:neo4j:Uri</c>, the default object storage provider, the Loki URL and <c>System:Status:Probes:PrometheusUrl</c>. A probe resolves its
    /// client (<c>IConnectionMultiplexer</c>, <c>QdrantClient</c>, <c>IDriver</c>) from the container when it runs, so the host registers those itself.
    /// </summary>
    public static IServiceCollection AddLariStatusHealthChecks(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var checks = services.AddHealthChecks();
        var timeout = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("System:Status:ProbeTimeoutSeconds", 3)));

        var redisConnectionString = configuration.GetConnectionString("Redis");
        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            checks.Add(Registration(Redis, sp => RedisStatusHealthCheck.FromMultiplexer(sp.GetRequiredService<IConnectionMultiplexer>), timeout));
            // INFO needs admin mode, which the shared connection must not have: the card reads it through its own connection.
            services.AddSingleton<IStorageStatisticsSource>(_ => RedisStorageStatisticsSource.FromConnectionString(redisConnectionString));
        }

        if (!string.IsNullOrWhiteSpace(configuration["Modules:qdrant:Host"])
            || !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Qdrant")))
        {
            checks.Add(Registration(Qdrant, sp => QdrantStatusHealthCheck.FromClient(sp.GetRequiredService<QdrantClient>), timeout));
        }

        if (!string.IsNullOrWhiteSpace(configuration["Modules:neo4j:Uri"]))
        {
            checks.Add(Registration(Neo4j, sp => Neo4jStatusHealthCheck.FromDriver(sp.GetRequiredService<IDriver>), timeout));
        }

        var storageProvider = configuration["Modules:storage:DefaultProvider"]?.Trim();
        if (string.IsNullOrWhiteSpace(storageProvider))
        {
            storageProvider = StorageUsageResolver.DefaultProviderName;
        }

        checks.Add(Registration(
            Storage,
            sp => new StorageStatusHealthCheck(() => StorageProbeTarget.From(sp.GetService<IStorageProviderRegistry>()?.TryGet(storageProvider))),
            timeout));

        var needsHttp = false;
        var lokiUrl = configuration.GetValue("Logging:Loki:Enabled", true)
            ? HttpReadyStatusHealthCheck.ReadyUrl(configuration["Logging:Loki:Url"], "/ready")
            : null;
        if (lokiUrl is not null)
        {
            needsHttp = true;
            checks.Add(Registration(Loki, sp => Http(sp, "Loki", lokiUrl, timeout), timeout));
        }

        var prometheusUrl = HttpReadyStatusHealthCheck.ReadyUrl(configuration["System:Status:Probes:PrometheusUrl"], "/-/ready");
        if (prometheusUrl is not null)
        {
            needsHttp = true;
            checks.Add(Registration(Prometheus, sp => Http(sp, "Prometheus", prometheusUrl, timeout), timeout));
        }

        if (needsHttp)
        {
            services.AddHttpClient(HttpReadyStatusHealthCheck.ClientName)
                .ConfigureHttpClient(client => client.Timeout = timeout)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        }

        return services;
    }

    private static HttpReadyStatusHealthCheck Http(IServiceProvider services, string label, Uri url, TimeSpan timeout)
        => new(label, services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpReadyStatusHealthCheck.ClientName), url, timeout);

    private static HealthCheckRegistration Registration(string name, Func<IServiceProvider, IHealthCheck> factory, TimeSpan timeout)
        => new(name, factory, HealthStatus.Unhealthy, StatusTag, timeout);
}
