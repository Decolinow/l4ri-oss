using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Modules.Application;

/// <summary>
/// The backend that holds a host's core state (users, tenants, module settings, secrets), as the admin Modules page
/// reports it. <see cref="Backend"/> is one of <see cref="HostPersistence.Memory"/>,
/// <see cref="HostPersistence.MongoDb"/>, <see cref="HostPersistence.PostgreSql"/> or <see cref="HostPersistence.Custom"/>.
/// </summary>
/// <param name="Backend">Stable lower-case identifier of the backend.</param>
/// <param name="DisplayName">Human-readable backend name.</param>
/// <param name="IsDurable">False when the state is lost on restart (in memory).</param>
/// <param name="ConfigurationKey">The host configuration key that selects the backend, when it is known.</param>
/// <param name="StoreType">Full name of the registered user store implementation, for a custom backend and diagnostics.</param>
public sealed record HostPersistenceInfo(
    string Backend,
    string DisplayName,
    bool IsDurable,
    string? ConfigurationKey,
    string? StoreType);

/// <summary>Which areas of the host's state a persistence backend keeps durably and which stay in process memory.</summary>
/// <param name="Durable">Areas stored by the selected backend.</param>
/// <param name="InMemory">Areas whose registered store is an in-memory one: lost on restart.</param>
public sealed record HostPersistenceCoverage(IReadOnlyList<string> Durable, IReadOnlyList<string> InMemory);

/// <summary>
/// Derives <see cref="HostPersistenceInfo"/> from what is actually registered: the implementation type of
/// <see cref="IUserAccessStore"/>, which every host registers and every persistence package replaces. Nothing has to be
/// declared by the persistence packages, and an unknown (host-specific) store reports <see cref="Custom"/> instead of failing.
/// </summary>
public static class HostPersistence
{
    /// <summary>Persistence reported when the store is in memory.</summary>
    public const string Memory = "memory";
    /// <summary>Persistence reported for MongoDB.</summary>
    public const string MongoDb = "mongodb";
    /// <summary>Persistence reported for PostgreSQL.</summary>
    public const string PostgreSql = "postgresql";
    /// <summary>Persistence reported for a store of another kind.</summary>
    public const string Custom = "custom";

    /// <summary>
    /// The host configuration key that makes a core persistence module present, by module name; null when the module is
    /// not selected by one well-known key.
    /// </summary>
    public static string? ConfigurationKeyForModule(string moduleName) => moduleName.ToLowerInvariant() switch
    {
        "mongodb" => "ConnectionStrings:Mongo",
        _ => null,
    };

    /// <summary>
    /// The implementation type of a registered store, looking through the access cache's invalidating decorators (they change nothing about
    /// where the data lives). Null for a null service.
    /// </summary>
    public static Type? StoreTypeOf(object? service)
        => service is null ? null : Unwrap(service, typeof(object));

    /// <summary>Classifies the implementation type of the registered <see cref="IUserAccessStore"/>.</summary>
    public static HostPersistenceInfo Describe(Type? userAccessStoreType)
    {
        if (userAccessStoreType is null)
        {
            return new HostPersistenceInfo(Custom, "Custom store", IsDurable: true, null, null);
        }

        var ns = userAccessStoreType.Namespace ?? string.Empty;
        var fullName = userAccessStoreType.FullName ?? userAccessStoreType.Name;
        if (InNamespace(ns, "Lari.AI.Persistence.MongoDB"))
        {
            return new HostPersistenceInfo(MongoDb, "MongoDB", true, ConfigurationKeyForModule("mongodb"), fullName);
        }

        if (InNamespace(ns, "Lari.AI.Persistence.PostgreSql"))
        {
            return new HostPersistenceInfo(PostgreSql, "PostgreSQL", true, null, fullName);
        }

        if (userAccessStoreType.Name.StartsWith("InMemory", StringComparison.Ordinal))
        {
            return new HostPersistenceInfo(Memory, "In memory", IsDurable: false, null, fullName);
        }

        return new HostPersistenceInfo(Custom, "Custom store", IsDurable: true, null, fullName);
    }

    private static readonly (string Area, Type[] Ports)[] Areas =
    [
        ("Users, tenants and settings", [typeof(IUserAccessStore), typeof(ITenantMembershipStore), typeof(ISystemSettingsStore)]),
        ("Sign-in sessions", [typeof(IAuthenticationSessionStore)]),
        // A lockout counter is ephemeral by design: when Redis holds it (a store outside the persistence packages) the area is
        // reported durable, because losing the counter on a Redis restart only resets a lockout window.
        ("Failed-login counters", [typeof(ILoginAttemptStore)]),
        ("Module enablement and configuration", [typeof(IModuleEnablementStore), typeof(IModuleConfigStore)]),
        ("Secrets", [typeof(ISecretStore)]),
        ("Integration catalogs", [typeof(IIntegrationCatalogStore), typeof(Lari.AI.Core.Integrations.OAuth.IMcpOAuthStore)]),
        ("Budgets and usage ledgers", [typeof(IBudgetStore), typeof(IEmbeddingUsageStore), typeof(IGenerationUsageStore), typeof(IEmbeddingPricingOverrideStore)]),
        ("Security audit", [typeof(ISecurityAuditStore)]),
        ("Agents", [typeof(IAgentRegistry), typeof(IAgentOverrideStore)]),
        ("Chat sessions and messages", [typeof(IChatSessionStore), typeof(IChatMessageStore)]),
        ("Runs, events and checkpoints", [typeof(IRunStore), typeof(IAgentRunEventStore), typeof(IRunCheckpointStore)]),
        ("Background tool actions", [typeof(IBackgroundActionStore)]),
        ("Budget holds", [typeof(IBudgetReservationStore)]),
        ("Memory governance", [typeof(IMemoryPolicyStore), typeof(IMemoryAuditStore)]),
        ("RAG catalog", [typeof(IRagCatalogStore)]),
        ("RAG cleanup tasks", [typeof(IRagCleanupStore)]),
    ];

    /// <summary>
    /// Classifies each area of the host's state by what is actually registered: an area is in memory when any of its
    /// stores is an in-memory implementation (a module gate around a store is looked through), otherwise durable. A store
    /// that cannot be built right now counts as durable (its backend is down, not absent).
    /// </summary>
    public static HostPersistenceCoverage DescribeCoverage(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var durable = new List<string>();
        var inMemory = new List<string>();
        foreach (var (area, ports) in Areas)
        {
            var anyInMemory = false;
            foreach (var port in ports)
            {
                try
                {
                    var service = services.GetService(port);
                    if (service is not null && IsInMemory(Unwrap(service, port)))
                    {
                        anyInMemory = true;
                    }
                }
                catch (Exception)
                {
                }
            }

            (anyInMemory ? inMemory : durable).Add(area);
        }

        return new HostPersistenceCoverage(durable, inMemory);
    }

    private static bool IsInMemory(Type type)
        => type.Name.StartsWith("InMemory", StringComparison.Ordinal)
            || (type.Namespace ?? string.Empty).Contains(".InMemory", StringComparison.Ordinal);

    // The module gates (ModuleGated*), the module store read caches (CachingModule*) and the agent overlay wrap the selected store in a private field; report the wrapped
    // store, looking through every layer.
    private static Type Unwrap(object service, Type port)
    {
        while (true)
        {
            var type = service.GetType();
            if (service is Lari.AI.Runtime.Identity.Caching.IInvalidatingStoreDecorator decorator)
            {
                service = decorator.InnerStore;
                continue;
            }

            if (!type.Name.StartsWith("ModuleGated", StringComparison.Ordinal)
                && !type.Name.StartsWith("CachingModule", StringComparison.Ordinal)
                && type.Name != "AgentOverlayRegistry")
            {
                return type;
            }

            object? next = null;
            foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic))
            {
                if (port.IsAssignableFrom(field.FieldType) && field.GetValue(service) is { } inner)
                {
                    next = inner;
                    break;
                }
            }

            if (next is null)
            {
                return type;
            }

            service = next;
        }
    }

    private static bool InNamespace(string ns, string root)
        => ns.Equals(root, StringComparison.Ordinal) || ns.StartsWith(root + ".", StringComparison.Ordinal);
}
