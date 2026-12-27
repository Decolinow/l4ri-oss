← [Runtime](index.md) · [Documentation home](../README.md)

# DI Registration & Tool Discovery

## Composite tool pipeline

The runtime uses a composite pattern to unify discovery, authorization, and
invocation across all tool sources. `AddLariCoreToolingServices()`
(`Lari/Lari.AI.Runtime/DependencyInjection/CoreToolingServiceExtensions.cs`) wires it.

### Registry

The effective `IToolRegistry` is a `ModuleGatedToolRegistry` over a `CompositeToolRegistry` that merges:
- `InMemoryToolRegistry` — local C# reflection tools (the [built-in tools](built-in-tools.md) and any host or module tools)
- `ManagedToolRegistry` — HTTP API tools and reviewed MCP tools, both read from `IIntegrationCatalogStore`

The MCP servers registered through the admin API (`stdio`, `http` and `sse`) run through `ManagedToolInvoker.InvokeMcpAsync` and `McpSessionPool`. A remote server gets its client from `McpRemoteClientFactory`, which `AddLariCoreToolingServices` and `AddLariCoreIntegrationManagementServices` register with the operator policy read from `Lari:Runtime:Mcp` (see the [MCP guide](mcp-servers.md)).

### Invoker

The effective `IToolInvoker` is a `CompositeToolInvoker` that dispatches to the first pair whose registry resolves the tool for the
caller's tenant. Each pair's registry is wrapped in `ModuleGatedToolRegistry`, so a tool whose module is disabled for the tenant is
not resolved and the invoker returns an error result (`Tool '<name>' is not enabled for this tenant.`) instead of running it. The pairs:
- `DefaultToolInvoker` over `InMemoryToolRegistry` — local C# tools (it runs `ReflectionToolInvoker`)
- `ManagedToolInvoker` over `ManagedToolRegistry` — HTTP API tools and MCP tools

Callers never use the invoker directly. Every tool call, whether it comes from the model loop, a deterministic plan, the
CLI bridge, a hook or a `ToolResult` placeholder, goes through `IToolCallPipeline` (`DefaultToolCallPipeline`): resolve,
validate, authorize, preflight (registered `IToolPreflight` services), approve, limit (`PrepareAsync`), then invoke, bound and record (`InvokeAsync`). The pipeline is
registered by `AddLariCoreToolingServices` over the invoker and registry above, and `DeferredToolCallPipeline` resolves it
on first use where a dependency cycle would otherwise form (placeholders). The architecture test
`ToolInvokers_AreCalledOnlyByThePipeline` fails when another production file mentions `IToolInvoker`; the admin "test this
tool" endpoint (`IntegrationsAdminController`) is the one deliberate exception, because it runs without a run or an agent.

### Tenant scoping

Both `GetDescriptorAsync(name, tenantId)` and tool lookups are tenant-scoped.
Managed tool registries resolve tools only among those visible to the
caller's tenant, preventing cross-tenant metadata disclosure.

The runtime resolves the descriptor of a tool in one place for the model loop, the deterministic loop, the approver
check and the host tool bridge. The live registry decides. The descriptor saved in `AgentDefinition.Tools` is used only
for names that no registry knows (a lightweight host with a custom invoker). A tool that a registry knows but does not
offer to the tenant, for example because its module is disabled, resolves to nothing: the saved snapshot cannot bring it
back, so the tool is neither exposed nor callable.

## DI registration

The community reference API (`Lari/Lari.AI.Api/Program.cs`) composes the runtime from these extension methods. Each is a
`TryAdd` registration, so a host can register its own implementation first.

```csharp
// Web: controllers, SignalR run hub, health checks, status, auth, authorization, rate limiting
services.AddLariWebApi().AddControllersAsServices();
services.AddLariWeb();                          // in-memory module registry, status service, pricing services
services.AddLariCoreAuthentication(configuration);
services.AddLariCoreAuthorization();
services.AddLariCoreRateLimiting();

// Stores: MongoDB primary when ConnectionStrings:Mongo is set (then Redis, when only ConnectionStrings:Redis is set),
// in-memory for everything else (Lari.AI.Hosting.Status). The MongoDB migrations run before the host bootstraps (RunLariApiMongoMigrationsAsync, Lari.AI.Persistence.MongoDB).
var persistence = services.AddLariApiCorePersistenceStores(configuration);
services.AddLariInMemoryRuntimeStores();         // agents, runs, sessions, messages, placeholders, secrets
services.AddLariInMemoryMemoryDefaults();
services.AddLariInMemoryFullTextMemoryBackend();   // skipped when MongoDB brings its own "fulltext" backend
services.AddLariApiModuleGatedRegistries(useRedis);                      // Lari.AI.Api helper

// Run execution
services.AddLariInMemoryRunEventBus();
services.AddLariPersistentRunEventHistoryStreaming();
services.AddLariInMemoryRunCancellationStore();
services.AddLariSingleNodeRunOrchestrator();    // or AddLariDistributedRunOrchestration() for several nodes

// Runtime services
services.AddLariCoreBillingServices(configuration);
services.AddLariCoreToolingServices();
services.AddLariCoreAgentSupportServices();     // hook service/executor, placeholder substitution
services.AddLariCoreSecretServices();           // needs LARI_ENCRYPTION_KEY
services.AddLariAgentOrchestration();           // DefaultAgent routing and skill-index placeholders
services.AddLariAgentExecutionRuntime(configuration);   // IAgentRuntime, limits, context, workspace, cleanup
services.AddLariCoreIntegrationManagementServices(configuration);
services.AddPrompts();
services.AddSkills();

// Documents, memory and retrieval, storage
services.AddLariDocumentServices();
services.AddLariCoreMemoryRetrievalServices(configuration);
services.AddLariInMemoryVectorStore();
services.AddLariStorageLocal(configuration);

// Providers and CLI agents
services.AddOpenRouter();
services.AddAnthropic();
services.AddLariCliAgentExecution(configuration);       // disabled unless Runtime:CliAgents:Enabled
services.AddLariTenantAwareProviderServices();

// After Build(): fail fast without an encryption key, apply the shared middleware, register tools
var app = builder.Build();
_ = app.Services.GetRequiredService<ISecretEncryptionService>();
app.UseLariWebApi();
await app.Services.InitializeLariCoreHostAsync(app.Configuration, defaultAgentOptions: defaultAgentOptions);
```

Persistence, vector store and provider choices are the host's. The reference host keeps in-memory defaults and does not
configure MongoDB, Qdrant, PostgreSQL or a durable orchestrator; a production host swaps in, for example,
`AddLariMongoPersistence(...)` or `AddLariPostgresPersistence(...)`, `AddLariRedisEventBus(...)`,
`AddLariRedisDistributedLock(...)`, `AddLariQdrantVectorStore(...)` and
`AddLariDistributedRunOrchestration()` (which registers `DistributedAgentRunOrchestrator`, `AbandonedRunRecoveryService` and the
continuation dispatcher). See [Persistence](../persistence/index.md) and the
[Api README](../../Lari/Lari.AI.Api/README.md) for the Redis selection rule (`ConnectionStrings:Redis`,
`Lari:Persistence:Redis:Required`).

`InitializeLariCoreHostAsync(configuration, registerEditionToolsAsync, defaultAgentOptions, bootstrapTenantId)`
(`Lari/Lari.AI.Runtime/Hosting/LariCoreHostInitializationExtensions.cs`) registers the built-in tools
(`RegisterLariCoreAgentToolsAsync`), runs the host's optional extra-tool callback, lets `ModuleToolRegistrar` register module and RAG
tools, bootstraps module enablement for the bootstrap tenant (default `default`) and, when `defaultAgentOptions` is given,
ensures the DefaultAgent exists ([orchestration](default-agent-orchestration.md#host-setup)).

For a minimal console setup without ASP.NET Core, see
[`Lari.Samples.ConsoleAgent`](../../Lari/Lari.Samples.ConsoleAgent/Program.cs) which wires `InMemoryAgentRuntime` directly with
an `InMemoryToolRegistry` and `DefaultChatClientProvider`.

To register the [Storage](../storage/index.md) capability alongside this,
see [Storage: DI Registration](../storage/index.md#di-registration) —
`AddLariStorage()` plus one `AddLariStorage*` call per provider.

## Tool discovery

`InMemoryToolRegistry` discovers public C# methods and exposes their schemas.

### Example registration

```csharp
var registry = new InMemoryToolRegistry();
await registry.RegisterAsync(new MyWeatherSkill());
```

Methods may use `[Description]` and `[ToolName]` to control model-visible
metadata. `[LariTool]` adds risk level, approval requirements, roles, and
permissions.

`ToolInvocationContext` and `CancellationToken` method parameters are
injected by the reflection invoker and omitted from model-visible schemas.

Discovery is opt-in: only a public method marked `[LariTool]` or `[ToolName]` becomes a tool, so `Dispose`, helpers and
overrides on a registered type are not exposed. A host that still relies on the old "every public method" behaviour
registers `new InMemoryToolRegistry(agentRegistry, ToolDiscoveryMode.Legacy)` itself before calling
`AddLariCoreToolingServices`, logs `LegacyRegistrations` (`TypeName.MethodName` of each method registered without an
attribute) and removes the override once that list is empty. A tool name is owned by one method: registering a name that
another type or method already owns (names compare case-insensitively) throws `InvalidOperationException` and registers
nothing of the failing type, and registering the same method again replaces only its instance.

The model-visible schema of a reflection tool is generated once, at registration, from the CLR parameter types
(`ToolSchemaGenerator`, on `System.Text.Json.Schema`) and stored in `ToolDescriptor.InputSchemaJson`. Nullable value types
(`int?`) allow `null` (`"type":["integer","null"]`), enums are strings with the allowed names, arrays and lists carry
`items`, records and classes become nested objects with `required`, `Guid` and `DateTimeOffset` are strings with a
`format`, a dictionary is an object, and a default value is written as `default`. A reference type read without
nullability context is not nullable. `Parameters` keeps the flat names for display. Some providers may not accept a type
array for a nullable value; if one rejects it, strip `"null"` in that provider's adapter, not in the generator.

There are exactly two builders and one validator. `ToolSchemaGenerator` builds the schema of a reflection tool from CLR types;
`ToolSchemaFromParameters` builds one from the flat parameter list, for API tools, the delegation tool of the CLI bridge
and descriptors saved on an agent without a schema. MCP tools carry the server's schema verbatim. The model-facing
function schema, the CLI bridge's `tools/list` (`inputSchema`) and the argument validator all read
`ToolDescriptor.InputSchemaJson`, so what a model or an external CLI is shown is what is checked.

A tool method may return `string`, a primitive, an enum, `Guid`, `DateTimeOffset`, `null`, or any object, and may be
synchronous or return `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>`. Strings are returned as they are, primitives as
invariant-culture text, `null` and a plain `Task` or `ValueTask` as an empty string, and any other object as JSON. An
exception thrown by the tool reaches the caller as itself, and an argument that matches no parameter is rejected with an
`ArgumentException` naming it.

## See also

- [Built-in Tools](built-in-tools.md) — the tools registered by default
- [Core: Tools, Hooks & Placeholders](../core/tools-hooks-placeholders.md) — the underlying `ToolDescriptor` contract
- [Modules](../modules/index.md) — how optional packages (providers, storage, vector search) self-register instead of being wired manually like the runtime core

