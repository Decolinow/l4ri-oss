using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.DependencyInjection;
using Neo4j.Driver;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;

namespace Lari.AI.Graph.Neo4j.DependencyInjection;

/// <summary>
/// <see cref="IServiceCollection"/> extensions that register the Neo4j graph storage module (memory tier, document graph factory,
/// query log, keyword index and storage statistics source).
/// </summary>
public static class LariNeo4jMemoryExtensions
{
    /// <summary>
    /// Registers the graph memory tier — self-registers
    /// a <see cref="ModuleDescriptor"/> (<see cref="ModuleCategory.GraphStorage"/>),
    /// the <see cref="IMemoryBackend"/> tier, and an <see cref="IGraphStoreFactory"/>
    /// so tenants/capabilities can resolve different Neo4j clusters. The graph
    /// document store and entity retrieval backend move behind the factory
    /// instead of being registered directly. The host can leave the generic
    /// <see cref="IGraphStoreHandle"/> default to Runtime with
    /// <paramref name="registerDefaultGraphStoreHandle"/>. Drivers are lazy
    /// (<c>GraphDatabase.Driver(...)</c> doesn't connect until a session
    /// actually runs a query), so registration never needs a reachable
    /// Neo4j instance.
    /// </summary>
    /// <remarks>
        /// <paramref name="name"/> lets a host register <em>additional</em>,
    /// independently-scaled Neo4j clusters as named modules (e.g. <c>"neo4j-memory-a"</c>).
    /// The unnamed registration is the canonical <c>"neo4j"</c> module and wires the eager
    /// <see cref="IGraphStoreHandle"/> default when requested, plus the in-memory
    /// graph tier (<see cref="IMemoryBackend"/>/<see cref="IQueryLogStore"/>/
    /// <see cref="IKeywordRetrievalBackend"/>); named registrations register only the
    /// descriptor + factory, so a tenant/capability bound to a named module
    /// resolves a separate cluster via <c>TenantAwareGraphStoreResolver</c>.
    /// </remarks>
    public static IServiceCollection AddLariNeo4jMemory(
        this IServiceCollection services,
        string uri = "bolt://127.0.0.1:7687",
        string user = "neo4j",
        string password = "",
        string? name = null,
        bool registerDefaultGraphStoreHandle = true,
        string? keywordAnalyzer = null)
    {
        var moduleName = string.IsNullOrWhiteSpace(name)
            ? "neo4j"
            : name.Trim().ToLowerInvariant();
        var isDefaultInstance = moduleName.Equals("neo4j", StringComparison.OrdinalIgnoreCase);

        if (isDefaultInstance)
        {
            // The driver is wrapped so every call is timed into lari.store.duration and lari.store.errors (store=neo4j).
            services.AddSingleton<IDriver>(_ => Lari.AI.Graph.Neo4j.Storage.Neo4jDriverMetrics.Wrap(GraphDatabase.Driver(
                uri, AuthTokens.Basic(user, password))));
            services.AddSingleton<IMemoryBackend, Neo4jMemoryBackend>();
            services.AddSingleton<IQueryLogStore, Neo4jQueryLogStore>();
            var analyzer = string.IsNullOrWhiteSpace(keywordAnalyzer)
                ? Neo4jKeywordRetrievalBackend.DefaultAnalyzer
                : keywordAnalyzer.Trim();
            services.AddSingleton<IKeywordRetrievalBackend>(sp =>
                new Neo4jKeywordRetrievalBackend(sp.GetRequiredService<IDriver>(), analyzer));
            // The Neo4j card of the Storage and health view reads the host-default instance only.
            services.AddSingleton<IStorageStatisticsSource>(sp =>
                new Neo4jStorageStatisticsSource(sp.GetRequiredService<IDriver>(), sp.GetService<IGraphStoreResolver>()));
        }

        services.AddSingleton<IGraphStoreFactory>(sp =>
            new Neo4jGraphStoreFactory(
                sp.GetService<IEntityExtractor>(),
                moduleName,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Uri"] = uri,
                    ["User"] = user,
                    ["Password"] = password
                }));

        // Single-cluster default: a tenant with no binding/enablement resolves
        // this cluster unless the host delegates the generic graph handle to
        // Runtime (registerDefaultGraphStoreHandle: false).
        if (isDefaultInstance && registerDefaultGraphStoreHandle)
        {
            services.AddSingleton<IGraphStoreHandle>(sp =>
                sp.GetServices<IGraphStoreFactory>()
                    .Single(factory => factory.ModuleName.Equals(
                        moduleName, StringComparison.OrdinalIgnoreCase))
                    .CreateStore(moduleName, new Dictionary<string, string>
                    {
                        ["Uri"] = uri,
                        ["User"] = user,
                        ["Password"] = password
                    }));
        }

        services.AddSingleton(new ModuleDescriptor(
            moduleName, ModuleCategory.GraphStorage,
            isDefaultInstance ? "Neo4j" : $"Neo4j ({moduleName})")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Uri", "Connection URI", "Neo4j Bolt connection URI (e.g. bolt://127.0.0.1:7687).", IsRequired: false, IsSecret: false, DefaultValue: uri),
                new ModuleParameterDefinition("User", "Username", "Neo4j username.", IsRequired: false, IsSecret: false, DefaultValue: user),
                new ModuleParameterDefinition("Password", "Password", "Neo4j password.", IsRequired: true, IsSecret: true, DefaultValue: null)
            ]
        });

        return services;
    }
}
