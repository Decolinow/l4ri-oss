using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Persistence.MongoDB.DependencyInjection;
using Lari.AI.Persistence.MongoDB.Integrations;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.Samples.ControlPlaneHost.Bootstrap;
using Lari.AI.VectorStorage.InMemory.DependencyInjection;
using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

// This local sample uses cleartext HTTP/2 (h2c) for gRPC on a dedicated port.
// REST and gRPC use separate listeners because Kestrel can't negotiate h2c
// on an Http1AndHttp2 endpoint.
var httpPort = builder.Configuration.GetValue<int?>("Lari:HttpPort");
var grpcHttp2Port = builder.Configuration.GetValue<int?>("Lari:GrpcHttp2Port");
if (httpPort is > 0 || grpcHttp2Port is > 0)
{
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        if (httpPort is > 0)
        {
            kestrel.ListenAnyIP(httpPort.Value, listen => listen.Protocols = HttpProtocols.Http1);
        }

        if (grpcHttp2Port is > 0)
        {
            kestrel.ListenAnyIP(grpcHttp2Port.Value, listen => listen.Protocols = HttpProtocols.Http2);
        }
    });
}

var remoteCapabilities = builder.Configuration
    .GetValue<string>("Distribution:RemoteCapabilities")?
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    ?? ["retrieval", "memory"];

builder.Services.AddControllers();

// Module system (IModuleRegistry + the /api/lari/status surface) and the
// Distribution gRPC control-plane side: dispatch client, target catalog,
// tenant-binding store, and the QueryControlPlane service
// (the distribution contract §7).
builder.Services.AddLariWeb();
// AddLariWeb's status service aggregates the agent/tool registries, so
// register empty in-memory ones — the control plane demo hosts neither.
builder.Services.AddSingleton<IAgentRegistry, InMemoryAgentRegistry>();
builder.Services.AddSingleton<IToolRegistry, InMemoryToolRegistry>();
builder.Services.AddDistributionControlPlane(builder.Configuration, remoteCapabilities);

// Persistence: MongoDB is the system-of-record when a connection string is
// configured, otherwise everything falls back to in-memory stores so the host
// (and every WebApplicationFactory-based test) boots with zero external
// infrastructure. MongoDB is used only for the stores this sample reads
// (the distribution contract §1).
var useMongo = !string.IsNullOrEmpty(builder.Configuration.GetConnectionString("Mongo"));
if (useMongo)
{
    builder.Services.AddLariMongoPersistence(
        builder.Configuration.GetConnectionString("Mongo")!,
        builder.Configuration["MongoDatabase"] ?? "lari");
    builder.Services.AddLariMongoRagCatalogStore();
    builder.Services.AddLariMongoMemoryGovernanceStores();
    builder.Services.AddLariMongoModuleEnablementStore();
    builder.Services.AddLariModuleCollectionProvisioningWorker();
}
else
{
    builder.Services.AddSingleton<ITenantStore, InMemoryTenantStore>();
    builder.Services.AddSingleton<ITenantMembershipStore, InMemoryTenantMembershipStore>();
    builder.Services.AddSingleton<IRagCatalogStore, InMemoryRagCatalogStore>();
    builder.Services.AddSingleton<IMemoryPolicyStore, InMemoryMemoryPolicyStore>();
    builder.Services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
    builder.Services.AddSingleton<IModuleConfigStore, InMemoryModuleConfigStore>();
    builder.Services.AddSingleton<ICapabilityBackendBindingStore, InMemoryCapabilityBackendBindingStore>();
}

// RAG policies are tenant-scoped templates kept in memory for this sample;
// they are never persisted to a system-of-record.
builder.Services.AddSingleton<IRagPolicyStore, InMemoryRagPolicyStore>();

builder.Services.AddModuleActivationService();

// Vector store: the shared Qdrant query-serving index when configured
// (the distribution contract §3.1 — reachable from both the control plane and
// every RAG worker), in-memory otherwise. The control plane only touches it
// during host bootstrap (seeding collections); all per-request RAG compute
// runs on module-plane workers.
var qdrantConfig = builder.Configuration.GetConnectionString("Qdrant");
if (!string.IsNullOrWhiteSpace(qdrantConfig))
{
    builder.Services.AddLariQdrantVectorStore(builder.Configuration);
}
else
{
    builder.Services.AddSingleton<IVectorStore, InMemoryVectorStore>();
    builder.Services.AddLariInMemoryVectorStore();
}

var app = builder.Build();

app.MapControllers();
app.MapLariStatus();
app.MapDistributionControlPlane();

// Host bootstrap: seed the demo tenants and their RAG/memory configuration
// (the distribution contract §1), then expose the
// control-plane query handlers so module-plane workers can resolve RAG/memory
// policies through the existing QueryControlPlane surface (§3.2).
await ControlPlaneSeeder.SeedAsync(app.Services, app.Configuration);

var queryHandlerRegistry = app.Services.GetRequiredService<IControlPlaneQueryHandlerRegistry>();
queryHandlerRegistry.Register(new RetrievalControlPlaneQueryHandler(
    app.Services.GetRequiredService<IRagPolicyStore>(),
    app.Services.GetRequiredService<IRagCatalogStore>()));
queryHandlerRegistry.Register(new MemoryControlPlaneQueryHandler(
    app.Services.GetRequiredService<IMemoryPolicyStore>()));

app.Run();

// Exposed for WebApplicationFactory-based integration tests
// (the distribution contract §1).
public partial class Program;
