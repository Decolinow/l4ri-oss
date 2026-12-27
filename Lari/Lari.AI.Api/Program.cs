using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Api.DependencyInjection;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Migrations;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Lari.AI.Documents;
using Lari.AI.Imaging.Magick;
using Lari.AI.Data.Streaming;
using Lari.AI.Observability.Hosting;
using Lari.AI.Observability.OpenTelemetry;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.DependencyInjection;
using Lari.AI.Runtime.Providers.Infrastructure;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Hosting;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.DependencyInjection;
using Lari.AI.Runtime.Plans.InMemory;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime;
using Lari.AI.VectorStorage.InMemory.DependencyInjection;
using Lari.AI.VectorStorage.InMemory.Storage;

var builder = WebApplication.CreateBuilder(args);

// Observability is opt-in by configuration. By default the host keeps instrumentation available and exports
// nothing unless the OpenTelemetry exporter settings say so. With Lari:Observability:Enabled=true the host uses
// the full observability pipeline instead (redacted logs, correlation id, OTLP/Loki log path, metrics mode); that
// call registers OpenTelemetry itself, so exactly one of the two paths runs.
if (builder.Configuration.GetValue<bool>("Lari:Observability:Enabled"))
{
    builder.ConfigureLariObservability(
        additionalActivitySources: [LariDiagnostics.ServiceName],
        additionalMeters: [LariDiagnostics.ServiceName]);
}
else
{
    builder.AddLariOpenTelemetry(
        additionalActivitySources: [LariDiagnostics.ServiceName],
        additionalMeters: [LariDiagnostics.ServiceName]);
}

var scrapeEndpoint = ApiScrapeEndpointOptions.FromConfiguration(builder.Configuration);
builder.Services.AddLariApiPrometheusScrapeEndpoint(scrapeEndpoint);
ApiModelCallContentScrubber.AddLariApiModelCallContentScrubber(builder.Services, builder.Configuration);
ApiDataProtection.AddLariApiDataProtection(builder.Services, builder.Configuration);
LocalDiskLayoutValidator.Validate(builder.Configuration);
// Replicated mode (Lari:Deployment:MultiReplica): one start failure that lists every unmet prerequisite, before any store is opened.
ReplicatedModeValidator.Validate(builder.Configuration);

builder.Host.UseDefaultServiceProvider(options =>
{
    options.ValidateScopes = true;
    options.ValidateOnBuild = true;
});

builder.Services.AddLariWebApi().AddControllersAsServices();
builder.Services.AddLariSystemStatus(builder.Configuration);
builder.Services.AddLariStatusHealthChecks(builder.Configuration);
builder.Services.AddLariWeb();
builder.Services.AddLariCoreAuthentication(builder.Configuration);
builder.Services.AddLariCoreAuthorization();
builder.Services.AddLariCoreRateLimiting(builder.Configuration);
// Lari:RateLimiting:Store=redis keeps the windows in Redis so a limit holds across replicas (process, the default, keeps them per replica).
builder.Services.AddLariApiRateLimitStore(builder.Configuration);

// Neo4j (graph storage) and Qdrant (vector storage) are optional community adapters. Each is registered only when
// an operator supplies an endpoint in host configuration (Modules:neo4j:Uri, Modules:qdrant:Host; the Compose install
// does), and the configuration is validated at startup. Neo4j leaves Runtime's in-memory graph handle as the generic
// default until a tenant/capability selects the module.
builder.Services.AddLariApiNeo4jGraphStorage(builder.Configuration);

// Core persistence is selected by configuration: MongoDB (ConnectionStrings:Mongo, the default of the Compose and Helm
// installs) wins over Redis (ConnectionStrings:Redis, optional), and nothing configured keeps process-local stores.
// Register the selected adapters first, then fill only unsupported ports with in-memory defaults. The connections stay
// lazy until a store is resolved; the MongoDB indexes are created before the host bootstraps its data (see below).
var corePersistence = builder.Services.AddLariApiCorePersistenceStores(builder.Configuration);
builder.Services.AddLariInMemoryRuntimeStores();
builder.Services.AddLariInMemoryMemoryDefaults();
if (corePersistence is not (CoreApiPersistence.Mongo or CoreApiPersistence.PostgreSql))
{
    // MongoDB and PostgreSQL bring their own "fulltext" memory backend; a second one beside it would store every memory twice.
    builder.Services.AddLariInMemoryFullTextMemoryBackend();
}

builder.Services.AddLariApiModuleGatedRegistries(corePersistence);
// A short read cache in front of the module enablement and configuration stores (read on every request and run). Lari:Modules:StoreCache:Enabled
// switches it off; Lari:Modules:StoreCache:TtlSeconds (default 5) is the longest a change made on another replica takes to be seen here.
builder.Services.AddLariModuleStoreCaching(options =>
{
    var section = builder.Configuration.GetSection("Lari:Modules:StoreCache");
    options.Enabled = section.GetValue("Enabled", true);
    options.Ttl = TimeSpan.FromSeconds(section.GetValue("TtlSeconds", ModuleStoreCacheOptions.DefaultTtl.TotalSeconds));
});

// The run event bus, the orchestrator and the event sequence allocator follow Lari:Runs:* (memory and single-node by default, Redis and
// distributed with replicas). The durable event history reads the bus feed, whichever bus it is.
builder.Services.AddLariApiRunInfrastructure(builder.Configuration, corePersistence);
builder.Services.AddLariPersistentRunEventHistoryStreaming();
// Designated-forwarder topology: set Lari:Streaming:ObserverEnabled=false on every replica but one.
builder.Services.Configure<StreamingOptions>(options =>
{
    if (builder.Configuration.GetValue<bool?>("Lari:Streaming:ObserverEnabled") is { } observerEnabled)
    {
        options.ObserverEnabled = observerEnabled;
    }
});
builder.Services.AddLariInMemoryRunCancellationStore();

builder.Services.AddLariCoreBillingServices(builder.Configuration);
// Personal access tokens (api/me/tokens) and outbound signed webhooks (api/admin/webhooks) with their delivery worker.
builder.Services.AddLariPersonalAccessTokens();
builder.Services.AddLariWebhooks(builder.Configuration);
builder.Services.AddLariApiBudgetHolds(builder.Configuration);
builder.Services.AddLariCoreToolingServices();
// Size limits of write_file and replace_text: Lari:Files:MaxFileBytes (10 MB) per file, Lari:Files:MaxWorkspaceBytes (500 MB) per workspace session; zero turns one off.
builder.Services.Configure<Lari.AI.Runtime.Tools.BuiltIn.FileSystemToolOptions>(builder.Configuration.GetSection("Lari:Files"));
builder.Services.AddLariCoreAgentSupportServices();
builder.Services.AddLariCoreSecretServices();
builder.Services.AddLariAgentOrchestration();
builder.Services.AddLariAgentExecutionRuntime(builder.Configuration);
// Work plans. The MongoDB and PostgreSQL stores come with the persistence above; these only fill what it did not register.
builder.Services.AddLariPlanInMemoryStores();
builder.Services.AddLariPlanPlanning();
builder.Services.AddLariPlanScheduling();
builder.Services.AddLariPlanHubEvents();
// Guardrails on input (runs and fork corrections), output and tools. They do nothing until Lari:Guardrails:Mode sets a mode.
builder.Services.AddLariGuardrails(builder.Configuration);
// The counters of the saved long chat messages follow Lari:Chat:QuotaStore (the durable provider's atomic store with replicas).
builder.Services.AddLariApiLargeInputQuota(builder.Configuration);
builder.Services.AddLariCoreIntegrationManagementServices(builder.Configuration);
builder.Services.AddPrompts();
builder.Services.AddSkills();

builder.Services.AddLariDocumentServices();
builder.Services.AddLariCoreMemoryRetrievalServices(builder.Configuration);
builder.Services.AddLariInMemoryVectorStore();
builder.Services.AddSingleton<IVectorStore>(provider =>
    provider.GetRequiredService<InMemoryVectorStore>());
// Registered after the in-memory default on purpose: when Qdrant is configured it becomes the default IVectorStore.
builder.Services.AddLariApiQdrantVectorStorage(builder.Configuration);
builder.Services.AddLariStorageLocal(builder.Configuration);
// The per-user media store (owner-only, expiring files; Lari:UserMedia:*) and its hourly expiry sweeper. The index is MongoDB or PostgreSQL when that persistence is selected, else in memory.
// Off (Lari:UserMedia:Enabled) for a replicated host without a durable index (MongoDB and PostgreSQL have one); the routes then answer 404 user_media_not_configured.
if (UserMediaHostSelection.IsEnabled(builder.Configuration, corePersistence))
{
    builder.Services.AddLariUserMedia(builder.Configuration);
    // The image library that turns on chat image attachments (the upload route and the imageUpload flag of GET api/lari/chat/limits).
    builder.Services.AddLariMagickImageSanitizer();
}
// The Parquet usage export (Billing:Export:*) is off by default; it needs the durable stores above and the storage providers, so it comes after them.
builder.Services.AddLariUsageExport(builder.Configuration);

// OpenRouter remains optional. Without a configured key, embedding requests
// fail explicitly and the API can still serve administration and health routes.
builder.Services.AddOpenRouter();
builder.Services.AddOpenRouterDefaultEmbeddingGenerator(_ =>
    new UnconfiguredEmbeddingGenerator());
// Anthropic (direct Messages API) is optional and tenant-configured like OpenRouter.
builder.Services.AddAnthropic();
// Gemini API (chat and embeddings, API key from Google AI Studio) is optional and tenant-configured as module google-gemini.
builder.Services.AddGoogleGeminiChat();
// The offline, deterministic chat provider exists only when the host opts in explicitly
// (Lari:Providers:LocalEcho:Enabled=true, or DefaultAgent:ChatClientName=local-echo). Nothing is registered otherwise.
if (LocalEchoServiceExtensions.IsSelected(builder.Configuration))
{
    builder.Services.AddLocalEchoChat();
}
// Claude Code, Codex and OpenCode run as CLI processes. Disabled unless
// Runtime:CliAgents:Enabled is true; see docs/runtime/cli-agents.md.
builder.Services.AddLariCliAgentExecution(builder.Configuration);
builder.Services.AddLariTenantAwareProviderServices();

var frontendOrigin = builder.Configuration["Frontend:BaseUrl"];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (!string.IsNullOrWhiteSpace(frontendOrigin))
    {
        policy.WithOrigins(frontendOrigin)
            .AllowAnyHeader()
            .AllowAnyMethod()
            // The paging headers must be exposed too: a browser hides every header that is not listed here, and the
            // web chat reads them to decide whether to offer "load older messages".
            .WithExposedHeaders(
                "X-Correlation-Id",
                "X-Trace-Id",
                "X-Lari-Has-More",
                "X-Lari-Next-Offset",
                "X-Lari-Next-Cursor",
                "X-Lari-Next-Before",
                "X-Lari-Truncated",
                "X-Lari-Total-Count");
    }
}));

var app = builder.Build();

// Secret and MFA encryption has no safe default. Fail during startup when
// the operator has not configured the key instead of failing on first use.
_ = app.Services.GetRequiredService<ISecretEncryptionService>();

// MongoDB persistence: create the collections and indexes first, so an unreachable database stops startup here and a
// unique index exists before the bootstrap below writes its first row.
if (corePersistence == CoreApiPersistence.Mongo)
{
    await app.Services.RunLariApiMongoMigrationsAsync();
}

// Opt-in: nothing is sent unless SecurityHeaders:ContentSecurityPolicy is set.
app.UseConfiguredContentSecurityPolicy(app.Configuration);

app.UseLariWebApi();

// Anonymous by design and off by default: keep it off the public ingress (see docs/observability/index.md).
app.MapLariApiScrapeEndpoint(scrapeEndpoint);

// The DefaultAgent is always registered. With DefaultAgent:ChatClientName empty (the default; Compose passes it empty) it
// is "automatic": the provider and model are resolved at run time, per tenant, from DefaultAgent:ProviderPreference (the
// first provider that is enabled and fully configured). A non-empty ChatClientName pins it (DefaultAgent:ModelId pairs
// with it; empty means the provider's default model). A model without a name keeps pointing at OpenRouter, as before.
var pinnedModelId = builder.Configuration["DefaultAgent:ModelId"]?.Trim() ?? string.Empty;
var pinnedClientName = builder.Configuration["DefaultAgent:ChatClientName"]?.Trim() ?? string.Empty;
if (pinnedClientName.Length == 0 && pinnedModelId.Length > 0)
{
    pinnedClientName = "OpenRouter";
}

var defaultAgentOptions = DefaultAgentOptions.CreateCore(pinnedClientName, pinnedModelId);

// Lari:Modules:SeedDefaults=true (Compose and Helm set it) seeds the module enablement of the bootstrap tenant; operator
// disables (Modules:{id}:Enabled=false) must be on record before the generic bootstrap would enable a module on its own.
await app.Services.ApplyExplicitDisablesAsync(app.Configuration);

await app.Services.InitializeLariCoreHostAsync(
    app.Configuration,
    defaultAgentOptions: defaultAgentOptions);

// Qdrant has no required module parameter, so the generic bootstrap does not enable it; do it for the bootstrap tenant.
await app.Services.EnableLariApiConfiguredRagBackendsAsync(app.Configuration);
await app.Services.SeedDefaultModulesAsync(app.Configuration);

app.Run();

/// <summary>Entry point type of the reference API, public so integration tests can start the host.</summary>
public partial class Program;
