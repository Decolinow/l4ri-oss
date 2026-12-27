using Lari.AI.Core.Modules.Domain;
using Lari.AI.Hosting.Status;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Integrations;
using Lari.AI.Persistence.MongoDB.Plans;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Distribution.Redis.DependencyInjection;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace Lari.AI.Hosting;

/// <summary>Registers the core persistence a host selected from its configuration (MongoDB, PostgreSQL or process-local stores) together with the Redis locks and caches and the access cache.</summary>
public static class CorePersistenceStoreExtensions
{
    /// <summary>Default database name of <c>Lari:Persistence:Mongo:Database</c>.</summary>
    public const string DefaultMongoDatabase = "lari";

    /// <summary>
    /// Selects the host's primary persistence from its configuration (see <see cref="CoreApiPersistenceSelection.ResolveProvider"/>:
    /// MongoDB, PostgreSQL or process-local stores), then fills any unimplemented core ports with the in-memory defaults. Redis, when
    /// configured, only supplies locks and caches and never holds core state, whatever the provider; with Redis the Redis failed-login
    /// counter wins (see <see cref="LoginAttemptStoreSelection"/>) and the access cache is registered last (see
    /// <see cref="ApiAccessCacheExtensions.AddLariApiAccessCache"/>). Connections stay lazy until a store is resolved, so
    /// registration needs no reachable server. With MongoDB the collection indexes are not created by a hosted service: call
    /// <c>RunLariApiMongoMigrationsAsync</c> (package <c>Lari.AI.Persistence.MongoDB</c>) on the built provider before the host
    /// bootstraps its data.
    /// </summary>
    /// <remarks>
    /// Keys read: <c>ConnectionStrings:Mongo</c>, <c>ConnectionStrings:Postgres</c>, <c>ConnectionStrings:Redis</c>,
    /// <c>Lari:Persistence:Provider</c>, <c>Lari:Persistence:Mongo:Required</c>, <c>Lari:Persistence:Mongo:Database</c> (default
    /// <see cref="DefaultMongoDatabase"/>), <c>Lari:Persistence:Mongo:TlsCaFile</c>, <c>Lari:Persistence:Redis:Required</c>,
    /// <c>Lari:Access:Cache:*</c> and the embedding price overrides. The MongoDB selection also marks the <c>mongodb-rag</c> module as
    /// host-configured.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>The persistence that was selected.</returns>
    /// <exception cref="InvalidOperationException">A required store is not configured, the provider value is not supported, or a connection string is not valid. The message names the key and never echoes the connection string.</exception>
    public static CoreApiPersistence AddLariApiCorePersistenceStores(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var mongoConnectionString = configuration.GetConnectionString("Mongo");
        if (configuration.GetValue<bool>("Lari:Persistence:Mongo:Required") && string.IsNullOrWhiteSpace(mongoConnectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:Mongo must be configured when Lari:Persistence:Mongo:Required is true.");
        }

        var redisConnectionString = configuration.GetConnectionString("Redis");
        if (configuration.GetValue<bool>("Lari:Persistence:Redis:Required") && string.IsNullOrWhiteSpace(redisConnectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:Redis must be configured when Lari:Persistence:Redis:Required is true.");
        }

        var selected = CoreApiPersistenceSelection.ResolveProvider(configuration);
        switch (selected)
        {
            case CoreApiPersistence.Mongo:
                var database = configuration["Lari:Persistence:Mongo:Database"];
                services.AddLariApiMongoPersistence(
                    mongoConnectionString!,
                    string.IsNullOrWhiteSpace(database) ? DefaultMongoDatabase : database.Trim(),
                    configuration);
                break;
            case CoreApiPersistence.PostgreSql:
                services.AddLariApiPostgresPersistence(configuration.GetConnectionString("Postgres")!);
                break;
        }

        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            services.AddLariApiRedisLocksAndCache(redisConnectionString!, configuration);
            if (selected == CoreApiPersistence.InMemory)
            {
                services.AddHostedService<RedisWithoutPersistenceProviderWarning>();
            }
        }

        services.AddLariInMemoryCorePersistenceStores();

        // Last, once the provider's counter (or the in-memory default) is registered: with Redis the Redis counter wins.
        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            services.UseRedisFirstLoginAttemptStore(redisConnectionString!);
        }

        // The access cache wraps the stores registered above (Redis when the host has it, otherwise nothing changes).
        services.AddLariApiAccessCache(configuration);

        return selected;
    }

    /// <summary>
    /// Redis as locks and cache, not as persistence: the distributed lock service and the run cancellation store (flags
    /// with a 10 minute TTL, shared by replicas), plus an ordinary, non-core <c>redis</c> module of category Cache. No core
    /// store is routed through Redis. The orchestrator and the run event bus follow <c>Lari:Runs:*</c>, not this registration.
    /// </summary>
    internal static IServiceCollection AddLariApiRedisLocksAndCache(
        this IServiceCollection services, string connectionString, IConfiguration? configuration = null)
    {
        try
        {
            _ = StackExchange.Redis.ConfigurationOptions.Parse(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new InvalidOperationException("ConnectionStrings:Redis is not a valid Redis connection string.");
        }

        // The bounds of the bus and the lock counters come from Lari:Redis:EventBus (validated here, so a wrong value stops the start
        // and names every problem); the memory thresholds of the health check from Lari:Redis:Memory.
        services.AddLariRedisDistribution(connectionString, options => configuration?.GetSection(RedisEventBusOptions.SectionName).Bind(options));
        // Tagged redis only: it is part of /health and not of readiness, so a full Redis does not make every pod unready.
        services.AddLariRedisMemoryHealthCheck(configuration);
        services.AddSingleton(new ModuleDescriptor("redis", ModuleCategory.Cache, "Redis (locks and cache)",
            "Distributed locks and run cancellation flags shared by API replicas. Not a persistence store: it holds nothing that must survive a restart.")
        {
            HostConfigurationKey = "ConnectionStrings:Redis",
            Parameters =
            [
                new ModuleParameterDefinition(
                    "ConnectionString", "Connection String",
                    "Redis connection string this host was started with.",
                    IsRequired: true, IsSecret: true, DefaultValue: null)
                { IsReadOnly = true }
            ]
        });
        return services;
    }

    /// <summary>
    /// Registers the PostgreSQL adapters: identity, authentication, settings, modules (enablement and configuration),
    /// secrets, billing and usage ledgers, security audit, agents, chat, runs with events and checkpoints, background
    /// actions, prompt and skill catalogs, placeholders, memories, memory policies, RAG policies, the storage
    /// preference, the RAG catalog with its cleanup tasks, the managed integration catalog, memory governance and the
    /// failed-login counters.
    /// </summary>
    internal static IServiceCollection AddLariApiPostgresPersistence(this IServiceCollection services, string connectionString)
    {
        try
        {
            _ = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or KeyNotFoundException)
        {
            // The builder message can quote the offending part of the string, which holds the password.
            throw new InvalidOperationException("ConnectionStrings:Postgres is not a valid PostgreSQL connection string.");
        }

        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresPersistence(services, connectionString);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresMemoryPolicyStores(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresRagPolicyStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresStoragePreferenceStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresUserMediaRecordStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresRagCatalogStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresIntegrationCatalogStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresMemoryGovernanceStores(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresLoginAttemptStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresScheduledTriggerRunStore(services);
        Lari.AI.Persistence.PostgreSql.DependencyInjection.LariPostgresExtensions.AddLariPostgresTokenAndWebhookStores(services);
        // The module gate wraps the concrete registry (the IAgentRegistry registration is replaced by the gate).
        services.AddSingleton<Lari.AI.Persistence.PostgreSql.Agents.PostgresAgentRegistry>();
        Lari.AI.Persistence.PostgreSql.Plans.PostgresPlanServiceExtensions.AddLariPlanPostgresStores(services);
        services.AddLariPostgresReadinessHealthCheck();
        return services;
    }

    /// <summary>
    /// Registers the MongoDB adapters the reference host persists: identity, tenants, memberships, settings,
    /// authentication sessions and login attempts, module enablement and configuration, secrets, integration catalogs,
    /// budgets and usage ledgers, embedding price overrides, memory governance and policies, the RAG catalog and
    /// policies, security audit, background actions, agents, chat sessions and messages, runs with their events,
    /// checkpoints and artifacts, prompt and skill catalogs, placeholders, user memories, CLI sessions and approvals.
    /// </summary>
    internal static IServiceCollection AddLariApiMongoPersistence(
        this IServiceCollection services,
        string connectionString,
        string databaseName,
        IConfiguration configuration)
    {
        ValidateMongoSettings(connectionString, databaseName);

        services.AddLariMongoPersistence(connectionString, databaseName, configuration["Lari:Persistence:Mongo:TlsCaFile"]);
        services.AddLariMongoLoginAttemptStore();
        services.AddLariMongoScheduledTriggerRunStore();
        services.AddLariMongoSecurityAuditStore();
        services.AddLariMongoTokenAndWebhookStores();
        services.AddLariMongoModuleEnablementStore();
        services.AddLariMongoEmbeddingPricingOverrideStore(EmbeddingPricingBinder.BindOverrides(configuration));
        services.AddLariMongoStoragePreferenceStore();
        services.AddLariMongoUserMediaRecordStore();
        services.AddLariMongoIntegrationCatalogStore();
        services.AddLariMongoMemoryGovernanceStores();
        services.AddLariMongoMemoryPolicyStores();
        services.AddLariMongoRagCatalogStore();
        services.AddLariMongoRagPolicyStore();
        services.AddLariPlanMongoStores();
        // The RAG catalog is part of the persistence this host selected: show its module as host-configured (core, not a
        // switch that looks "Disabled" while the catalog is in fact in MongoDB).
        MarkHostConfigured(services, "mongodb-rag", "ConnectionStrings:Mongo");

        // The collection migrations (indexes) run before the host bootstraps its data (RunLariApiMongoMigrationsAsync in Lari.AI.Persistence.MongoDB).
        // The generic hosted service would run them only at app.Run(), after the bootstrap, so it is not used here.
        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(IHostedService)
                && services[index].ImplementationType == typeof(Lari.AI.Persistence.MongoDB.Migrations.MongoIndexMigrationService))
            {
                services.RemoveAt(index);
            }
        }

        services.AddLariMongoReadinessHealthCheck();
        return services;
    }

    private static void MarkHostConfigured(IServiceCollection services, string moduleName, string hostConfigurationKey)
    {
        for (var index = services.Count - 1; index >= 0; index--)
        {
            if (services[index].ServiceType == typeof(ModuleDescriptor)
                && services[index].ImplementationInstance is ModuleDescriptor descriptor
                && string.Equals(descriptor.Name, moduleName, StringComparison.OrdinalIgnoreCase))
            {
                services[index] = ServiceDescriptor.Singleton(
                    descriptor with { IsCore = true, HostConfigurationKey = hostConfigurationKey });
                return;
            }
        }
    }

    private static void ValidateMongoSettings(string connectionString, string databaseName)
    {
        try
        {
            _ = MongoUrl.Create(connectionString);
        }
        catch (Exception exception) when (exception is MongoConfigurationException or ArgumentException or FormatException)
        {
            // Never echo the driver message: it can contain the offending part of the connection string, which holds
            // the password.
            throw new InvalidOperationException("ConnectionStrings:Mongo is not a valid MongoDB connection string.");
        }

        // MongoDB's own limits: 1 to 63 characters (the Atlas/Cosmos-compatible bound) without these characters.
        if (databaseName.Length is 0 or > 63 || databaseName.IndexOfAny(InvalidDatabaseNameChars) >= 0)
        {
            throw new InvalidOperationException(
                "Lari:Persistence:Mongo:Database is not a valid MongoDB database name.");
        }
    }

    private static readonly char[] InvalidDatabaseNameChars = ['/', '\\', '.', ' ', '"', '$', '*', '<', '>', ':', '|', '?', '\0'];
}

/// <summary>Logs once that Redis is configured without a persistence provider: state stays in memory and Redis only coordinates.</summary>
internal sealed class RedisWithoutPersistenceProviderWarning(ILogger<RedisWithoutPersistenceProviderWarning> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Redis is configured but no persistence provider is: state is kept in memory, Redis is used for locks and cancellation flags only");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
