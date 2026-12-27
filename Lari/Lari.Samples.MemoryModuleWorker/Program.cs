using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;
using Microsoft.AspNetCore.Server.Kestrel.Core;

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

// Demo-only local stand-in — a real worker would wire the ranker that
// matches its locally-configured memory search pipeline
// (Lari.AI.Runtime.Memory.Ranking) rather than hard-coding the pilot's
// fusion strategy. Only the strategy a worker advertises to its tenants
// should be configurable here (02-technical-contracts.md §4).
builder.Services.AddSingleton<IMemoryResultRanker>(
    new FusedMemoryRanker(new ReciprocalRankFusion(), MemoryRankingStrategyKind.ReciprocalRankFusion));

builder.Services.AddDistributionModuleWorker(builder.Configuration);

var app = builder.Build();

app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
    .Register(new MemoryRankInvocationHandler(app.Services.GetRequiredService<IMemoryResultRanker>()));

app.MapDistributionModuleWorker();

app.Run();

// Exposed for WebApplicationFactory-based integration tests
// (the distribution contract §3).
public partial class Program;
