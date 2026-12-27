← [Persistence](index.md) · [Documentation home](../README.md)

# Vector and graph storage

This guide covers the three optional retrieval backends: `Lari.AI.VectorStorage.Qdrant`, `Lari.AI.VectorStorage.InMemory` and `Lari.AI.Graph.Neo4j`. They implement the Core `IVectorStore`, `IGraphStoreHandle` and memory/keyword contracts used by [RAG](../rag/index.md) and memory. They do not provision the service: the host runs Qdrant or Neo4j and supplies endpoints and credentials.

## Purpose and boundary

| Package | Backend | What it provides |
| --- | --- | --- |
| `Lari.AI.VectorStorage.Qdrant` | Qdrant over gRPC | `IVectorStore` (default instance), a module descriptor and an `IVectorStoreFactory` for tenant-resolved clients. |
| `Lari.AI.VectorStorage.InMemory` | Process memory | An `IVectorStoreFactory` and module descriptor; data is lost on restart. It does not become the host-wide default `IVectorStore`. |
| `Lari.AI.Graph.Neo4j` | Neo4j over Bolt | The graph document store and entity retrieval (behind `IGraphStoreFactory`), plus, for the default instance, `IMemoryBackend`, `IQueryLogStore` and `IKeywordRetrievalBackend`. |

Neither vector store enforces tenant isolation itself. RAG and memory code namespace collection names per tenant, and both stores share one server or process across tenants (`InMemoryVectorStoreFactory` returns the single registered store for every tenant).

## Registration

```csharp
// Qdrant: from ConnectionStrings:Qdrant (default localhost), or explicit settings
services.AddLariQdrantVectorStore(configuration);
services.AddLariQdrantVectorStore(host: "localhost", port: 6334);

// Additional, independently routed Qdrant cluster (module id "qdrant-rag-a")
services.AddLariQdrantVectorStore(host: "qdrant-a.internal", name: "qdrant-rag-a");

services.AddLariInMemoryVectorStore();

services.AddLariNeo4jMemory(uri: "bolt://localhost:7687", user: "neo4j", password: "<secret>");
```

- `AddLariApiQdrantVectorStorage(configuration)` and `AddLariApiNeo4jGraphStorage(configuration)` register the modules from `Modules:qdrant:*` and `Modules:neo4j:*` only when an endpoint is configured (for Qdrant also `ConnectionStrings:Qdrant`, when `Modules:qdrant:Host` is unset; an API key needs the module host), and validate the values at start (a bare Qdrant host name, a port from 1 to 65535, a Neo4j URI without credentials and a password with it).
- `AddLariQdrantVectorStore(configuration, connectionStringName = "Qdrant")` reads `ConnectionStrings:{connectionStringName}`, falling back to `localhost`. The value is a bare host name, `host:port`, `[ipv6]:port` or an absolute `http`/`https` URI. A value containing `://` is parsed as a URI (any other scheme is rejected); an `https` scheme turns TLS on and a non-default URI port overrides `6334`. A `host:port` value uses that port as the gRPC port with TLS off; use an `https://` URI to enable TLS.
- The explicit overload takes `host` (default `localhost`), `port` (default `6334`, gRPC), `https`, `apiKey`, `name` and `allowInsecureApiKey`. TLS defaults to on when an API key is given. A key combined with plain HTTP throws `InvalidOperationException` at registration unless `allowInsecureApiKey` is `true`.
- Only the unnamed (`qdrant`) registration registers the eager `QdrantClient` and the default `IVectorStore`. A named registration lowercases and trims `name` and adds only a descriptor and factory, so a tenant or capability bound to it resolves a separate cluster.
- `AddLariNeo4jMemory` defaults are `uri` `bolt://127.0.0.1:7687`, `user` `neo4j`, an empty `password`, and `registerDefaultGraphStoreHandle: true`. The unnamed registration (`neo4j`) registers the `IDriver`, `IMemoryBackend`, `IQueryLogStore`, `IKeywordRetrievalBackend` and, when `registerDefaultGraphStoreHandle` is true, the default `IGraphStoreHandle`. A named registration adds only a descriptor and factory. The driver connects lazily, so registration does not prove the server is reachable.
- `AddLariInMemoryVectorStore()` is additive. A tenant uses it when no persistent vector module is enabled for it, or when it chooses it (`PUT api/admin/modules/active-vector-store` or a backend binding).

## Reference API and Compose

The community API (`Lari.AI.Api`) references both packages. It registers Qdrant when `Modules:qdrant:Host` or `ConnectionStrings:Qdrant` is set (the module host wins) and Neo4j when `Modules:neo4j:Uri` is set (with `Password`); both are validated at startup (a `Host` that carries a port or scheme, a port outside 1 to 65535, a non-Bolt URI, a URI with credentials, a missing password, or an API key over plain HTTP without `AllowInsecureApiKey` stop the start with a message that names the key and never the secret). When Qdrant is configured it is the host default `IVectorStore`. These host values also pin the endpoints against tenant overrides. For the bootstrap tenant the host enables the configured modules at start, so Qdrant is the active vector store and Neo4j the active graph store without further steps. `Lari/Lari.AI.Api/compose.yaml` starts both services; see [RAG stores](../../Lari/Lari.AI.Api/README.md#rag-stores-qdrant-and-neo4j) and [Validate RAG locally](../rag/validate-locally.md). The Helm chart `l4ri-app` deploys them too, see its [README](../../helm/l4ri-app/README.md).

## Configuration

Values resolve per module as described in [Modules](../modules/index.md): host configuration, then tenant-stored values, then the descriptor default. The registration arguments above are the host's startup defaults.

### `qdrant` (and named instances)

| Parameter | Required | Default | Secret | Effect |
| --- | --- | --- | --- | --- |
| `Host` | no | `localhost` (named instance: the `host` argument) | no | gRPC host. |
| `Port` | no | `6334` (named instance: the `port` argument) | no | gRPC port; an unparsable value falls back to `6334`. |
| `Https` | no | `false`, or `true` when an API key is configured | no | TLS for the gRPC connection. |
| `ApiKey` | no | none | yes | Qdrant API key. It is never sent over plain HTTP unless `AllowInsecureApiKey` is set. |
| `AllowInsecureApiKey` | no | `false` | no | Operator override that permits the API key over a non-TLS connection. Read-only: module administration lists it, but a tenant cannot change it (a tenant `PUT` returns 409); set it in host configuration (`Modules:qdrant:AllowInsecureApiKey`). Leave `false`. |

Because `Host`, `Port` and `ApiKey` are tenant-resolvable, pin them in host configuration (`Modules:qdrant:Host` and so on) when tenants must not select the server that receives the key.

### `in-memory-vector`

The single parameter `Mode` (default `in-process`) exists only so the module resolves at least one value; nothing reads it. There is nothing to configure.

### `neo4j` (and named instances)

| Parameter | Required | Default | Secret | Effect |
| --- | --- | --- | --- | --- |
| `Uri` | no | the `uri` argument (`bolt://127.0.0.1:7687`) | no | Bolt URI. |
| `User` | no | the `user` argument (`neo4j`) | no | Username. |
| `Password` | yes | none shown; the factory falls back to the `password` argument | yes | Password. It is deliberately not published as a descriptor default. |

## Behavior and limits

- **Vector contract.** `CreateCollectionAsync` is idempotent only for identical dimension and distance; a different dimension or distance throws `InvalidOperationException` in Qdrant and in the in-memory store, which also rejects upserts and searches with a vector of the wrong length. A search on a missing collection returns no results. `MinScore` is inclusive in both stores; Qdrant sends the server threshold only for a positive minimum and applies the inclusive check locally.
- **Record ids.** Qdrant keeps the caller's id in the reserved payload key `__lari_id`, hides it from search results, and returns the original id even when it is not a GUID.
- **Document id index.** Qdrant collections get a keyword payload index on `documentId`, also when an existing collection is created again, so deleting or searching one document does not read every point. Deleting a collection that does not exist is not an error.
- **Metadata filters.** A string, integer or boolean condition matches a payload field of the same type only.
- **Graph.** The RAG graph stores `:Document` and `:Chunk` nodes with `tenantId` and `collectionId`; `:Entity` nodes are shared per tenant. The Neo4j keyword backend turns user text into at most 32 distinct lower-cased word tokens joined with OR, so Lucene operators and phrase or wildcard syntax are not supported. Its full-text index `keywordChunkText_standard_folding` covers the text, the title, the section path and the collection name, so one search only ranks its own collection. The default analyzer `standard-folding` ignores case and accents and does no stemming; set `Modules:neo4j:KeywordAnalyzer` (or the `keywordAnalyzer` argument of `AddLariNeo4jMemory`) to another analyzer of the server, such as `portuguese` or `english`, and a new index is built from the stored chunks. An index of an earlier version or of another analyzer is kept; `keywordChunkContentByCollection` and `keywordChunkContent` answer while the new one is being built and can be dropped once it is `ONLINE` (`DROP INDEX keywordChunkContent`). The first use also creates a uniqueness constraint on (`collectionName`, `chunkId`), or a plain index when the database already holds duplicates, and an index on (`collectionName`, `documentId`).
- **Graph without Neo4j.** A host that does not register `Lari.AI.Graph.Neo4j` uses `InMemoryGraphDocumentStore` from `Lari.AI.Runtime` for the document graph: nothing is persisted, and its search matches by whole-word terms (a chunk matches when it holds at least one query word in its text, an entity name or its section path; more distinct matches rank first) instead of the Neo4j substring match. The rules are in [Hybrid search and fusion](../rag/index.md#hybrid-search-and-fusion).
- **Resolver cache.** Tenant-aware resolvers keep what they built for a tenant and module for 30 seconds by default (`ModuleResolutionCacheOptions.Ttl`), so a module or parameter change takes effect within that time. An object a resolver replaces or drops (a graph store handle that owns a Neo4j driver, a vector store or embedding client, anything that is `IDisposable` or `IAsyncDisposable`) is disposed once, after a grace period of 2 minutes by default (`ModuleResolutionCacheOptions.RetireGrace`) so a request that already holds it can finish, and every object is disposed when the host shuts down. Keep the grace period longer than your longest store request. A disposal failure is logged as a warning and never reaches the caller.

## Failures and security

- A `ConnectionStrings:Qdrant` value with an empty host, a non-numeric or out-of-range port, or a scheme other than `http`/`https` fails registration with an `ArgumentException` naming the key. A tenant module `Host` that carries a port or scheme (`host:port`, `http://host`) is rejected the same way; set `Port` separately.
- A refused insecure Qdrant key fails at registration (default instance) or when the factory builds a client (tenant-resolved instance).
- The Qdrant and Neo4j credentials belong in host configuration or a secret store; the Neo4j password is not exposed as a module default.

## Verification status

| Check | Status |
| --- | --- |
| Qdrant connection policy and point-id mapping | Unit tests in `Lari.AI.VectorStorage.Qdrant.Tests`. |
| Vector, graph, keyword and memory contracts | Shared contract suites in `Lari.AI.ContractTests`, run in memory and against Qdrant and Neo4j in `Lari.AI.Persistence.Integration.Tests` (Testcontainers or configured endpoints; see its [README](../../Lari/Lari.AI.Persistence.Integration.Tests/README.md)). |
| Endpoint parsing (host, `host:port`, `[ipv6]:port`, URI, rejected values) | Unit tests in `Lari.AI.VectorStorage.Qdrant.Tests`. |
| Qdrant Cloud and TLS with a real API key, Neo4j clusters and Aura | Not checked by this repository. |

## Related documentation

- [Persistence adapters](index.md), including [tenant and capability bindings](index.md#tenant-and-capability-bindings)
- [RAG](../rag/index.md) for how collections, hybrid search and fusion use these backends
- [Package inventory](../packages/index.md) and [Modules](../modules/index.md)
