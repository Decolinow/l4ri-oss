using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j;

/// <summary>
/// Factory that builds a <see cref="Neo4jGraphStoreHandle"/> (document graph +
/// entity retrieval) for a Neo4j GraphStorage module from resolved per-tenant
/// configuration layered over its registration defaults. Registration defaults are kept inside the
/// factory and are never copied to the public module descriptor; resolved host
/// or tenant configuration overrides them. The driver is created lazily per
/// handle (<c>GraphDatabase.Driver(...)</c> doesn't connect until a session runs
/// a query), so creating a handle never needs a reachable Neo4j instance.
/// </summary>
public sealed class Neo4jGraphStoreFactory : IGraphStoreFactory, IDurableMemoryComponent
{
    /// <inheritdoc/>
    public string DurableComponentName => "Neo4j graph store";

    private readonly string _moduleName;
    private readonly IEntityExtractor? _entityExtractor;
    private readonly IReadOnlyDictionary<string, string> _registrationDefaults;

    /// <summary>Creates a factory with no registration defaults: <see cref="CreateStore"/> then uses only the configuration it is given, and the built-in defaults for the keys it lacks.</summary>
    /// <param name="entityExtractor">Entity extractor handed to the retrieval backend of every created handle; <see langword="null"/> leaves the backend on the verbatim search.</param>
    /// <param name="moduleName">Module name this factory answers to (<see cref="ModuleName"/>).</param>
    public Neo4jGraphStoreFactory(IEntityExtractor? entityExtractor = null, string moduleName = "neo4j")
        : this(entityExtractor, moduleName, registrationDefaults: null)
    {
    }

    internal Neo4jGraphStoreFactory(
        IEntityExtractor? entityExtractor,
        string moduleName,
        IReadOnlyDictionary<string, string>? registrationDefaults)
    {
        _entityExtractor = entityExtractor;
        _moduleName = moduleName;

        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (registrationDefaults is not null)
        {
            foreach (var (key, value) in registrationDefaults)
            {
                defaults[key] = value;
            }
        }

        _registrationDefaults = defaults;
    }

    /// <inheritdoc/>
    /// <remarks>The name given at construction: the canonical <c>neo4j</c> module, or the name of an additional cluster registered with <c>AddLariNeo4jMemory</c>.</remarks>
    public string ModuleName => _moduleName;

    /// <inheritdoc/>
    /// <remarks>
    /// Reads <c>Uri</c> (default <c>bolt://127.0.0.1:7687</c> when blank), <c>User</c> (default <c>neo4j</c> when blank) and <c>Password</c>
    /// (default empty; basic authentication), case-insensitively; a key in <paramref name="config"/> overrides the registration default of the
    /// same key. The <paramref name="moduleName"/> argument is not used. Each call creates a new metered driver (lazy: no connection is made
    /// until a query runs) owned by the returned <see cref="Neo4jGraphStoreHandle"/>, which also carries the memory graph over the same driver;
    /// the caller disposes the handle.
    /// </remarks>
    public IGraphStoreHandle CreateStore(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        // The module resolver supplies host > tenant > descriptor-default values.
        // The registration arguments are the lower-priority fallback, which is
        // especially important for Password because it must not be exposed as a
        // descriptor default. Copy both sources so caller-owned dictionaries are
        // never retained or mutated.
        var effectiveConfig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in _registrationDefaults)
        {
            effectiveConfig[key] = value;
        }

        foreach (var (key, value) in config)
        {
            effectiveConfig[key] = value;
        }

        var uri = effectiveConfig.TryGetValue("Uri", out var uriValue) && !string.IsNullOrWhiteSpace(uriValue)
            ? uriValue
            : "bolt://127.0.0.1:7687";
        var user = effectiveConfig.TryGetValue("User", out var userValue) && !string.IsNullOrWhiteSpace(userValue)
            ? userValue
            : "neo4j";
        var password = effectiveConfig.TryGetValue("Password", out var passwordValue)
            ? passwordValue
            : string.Empty;

        var driver = Neo4jDriverMetrics.Wrap(GraphDatabase.Driver(uri, AuthTokens.Basic(user, password)));
        var documentStore = new Neo4jGraphDocumentStore(driver);
        var retrievalBackend = new EntityGraphRetrievalBackend(driver, documentStore, _entityExtractor);
        var memoryGraph = new Neo4jMemoryGraphStore(driver);
        return new Neo4jGraphStoreHandle(
            documentStore, retrievalBackend, driver, new MemoryGraphBackend(memoryGraph, memoryGraph, "neo4j"));
    }
}
