using Lari.AI.Distribution.Redis.Monitoring;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Registers the health checks of the stores a host uses: the MongoDB and PostgreSQL readiness checks and the Redis memory check. Each
/// one is a separate call, so a host adds only the checks of the stores it runs, and only then pulls the client library of that store.
/// </summary>
public static class ReadinessHealthChecksExtensions
{
    /// <summary>
    /// Adds the <c>mongodb</c> check (tags <c>ready</c> and <c>status</c>): a <c>ping</c> of the registered <c>IMongoDatabase</c> with a 3 second
    /// timeout. The result names no server, user or connection string.
    /// </summary>
    public static IServiceCollection AddLariMongoReadinessHealthCheck(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHealthChecks().AddCheck<MongoReadinessHealthCheck>("mongodb", tags: ["ready", "status"]);
        return services;
    }

    /// <summary>
    /// Adds the <c>postgresql</c> check (tags <c>ready</c> and <c>status</c>): <c>SELECT 1</c> through the registered <c>NpgsqlDataSource</c> with a
    /// 3 second timeout. The result names no server or user.
    /// </summary>
    public static IServiceCollection AddLariPostgresReadinessHealthCheck(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHealthChecks().AddCheck<PostgresReadinessHealthCheck>("postgresql", tags: ["ready", "status"]);
        return services;
    }

    /// <summary>
    /// Adds the <c>redis-memory</c> check: degraded at <c>Lari:Redis:Memory:WarnPercent</c> and unhealthy at <c>CriticalPercent</c> of the Redis
    /// memory the memory probe last read. Tagged <c>redis</c> only: it shows in <c>/health</c> and never makes a pod unready. The host registers
    /// the memory probe through <c>AddLariRedisDistribution</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Source of <c>Lari:Redis:Memory</c>; the defaults apply when <see langword="null"/>.</param>
    public static IServiceCollection AddLariRedisMemoryHealthCheck(this IServiceCollection services, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<RedisMemoryHealthOptions>().Configure(options => configuration?.GetSection(RedisMemoryHealthOptions.SectionName).Bind(options));
        services.AddHealthChecks().AddCheck<RedisMemoryHealthCheck>("redis-memory", tags: ["redis"]);
        return services;
    }
}
