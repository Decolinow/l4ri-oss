using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Grpc.Configuration;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Lari.Samples.Common;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

// This local sample uses a dedicated cleartext HTTP/2 (h2c) gRPC listener —
// see the ControlPlaneHost Program.cs comment.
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

// The worker holds its own connection to the shared query-serving vector
// index, never to any system-of-record store (the distribution contract §3.1).
// It uses the real Qdrant index when a connection string is configured;
// without one it falls back to an in-process store
// so the WebApplicationFactory-based integration tests run infra-free
var qdrantConfig = builder.Configuration.GetConnectionString("Qdrant");
if (!string.IsNullOrWhiteSpace(qdrantConfig))
{
    string qdrantHost = "localhost";
    var qdrantPort = 6334;
    var qdrantHttps = false;

    if (Uri.TryCreate(qdrantConfig, UriKind.Absolute, out var qdrantUri))
    {
        qdrantHost = qdrantUri.Host;
        qdrantHttps = qdrantUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (!qdrantUri.IsDefaultPort)
        {
            qdrantPort = qdrantUri.Port;
        }
    }
    else
    {
        qdrantHost = qdrantConfig;
    }

    builder.Services.AddLariQdrantVectorStore(qdrantHost, port: qdrantPort, https: qdrantHttps);
}
else
{
    builder.Services.AddSingleton<IVectorStore, InMemoryVectorStore>();
}

// Demo-only local stand-in for a real embedding provider (Lari.AI.Providers.*)
// — deterministic, so tests and the smoke script get stable results.
builder.Services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>, DeterministicEmbeddingGenerator>();
// The worker keeps no usage ledger: the collector hands each request's embedding calls back to the control plane.
builder.Services.AddSingleton<RetrievalUsageCollector>();
builder.Services.AddSingleton<IRagServiceFactory>(provider => new DefaultRagServiceFactory(
    provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
    usageTracker: provider.GetRequiredService<RetrievalUsageCollector>()));

builder.Services.AddDistributionModuleWorker(builder.Configuration);

var app = builder.Build();

var worker = app.Services.GetRequiredService<ModuleWorkerOptions>();
app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
    .Register(new RetrievalInvocationHandler(
        app.Services.GetRequiredService<IRagServiceFactory>(),
        app.Services.GetRequiredService<IVectorStore>(),
        new ControlPlaneRetrievalCollectionResolver(
            app.Services.GetRequiredService<IControlPlaneQueryClient>(),
            app.Services.GetRequiredService<ITenantClaimSigner>(),
            worker.TargetName,
            worker.ServiceToken),
        app.Services.GetRequiredService<RetrievalUsageCollector>()));

app.MapDistributionModuleWorker();

app.Run();

// Exposed for WebApplicationFactory-based integration tests
// (the distribution contract §2).
public partial class Program;
