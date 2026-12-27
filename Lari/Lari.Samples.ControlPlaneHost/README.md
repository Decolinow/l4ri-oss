# Lari.Samples.ControlPlaneHost

The control plane of the distributed sample: an ASP.NET Core host that serves the Distribution control-plane gRPC surface, routes Retrieval and Memory work to remote workers and exposes a few demonstration endpoints. It runs with no external service (in-memory catalogs, in-memory vector store); MongoDB and Qdrant are optional. The whole topology, its smoke script and its Docker Compose file are described in the [distributed sample guide](../../docs/examples/distributed.md).

## Run

From the repository root:

```bash
dotnet run --project Lari/Lari.Samples.ControlPlaneHost
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `Lari:HttpPort` | `15080` | REST listener (HTTP/1.1). |
| `Lari:GrpcHttp2Port` | `15000` | Cleartext HTTP/2 (h2c) gRPC listener, for local use only. |
| `ConnectionStrings:Mongo` | empty | A connection string switches the catalogs to MongoDB; empty keeps in-memory stores. |
| `ConnectionStrings:Qdrant` | empty | A Qdrant address switches the vector store to Qdrant; empty keeps the in-memory store, which a second process cannot share. |
| `Distribution:SeedTenants` | `tenant-a`, `tenant-b` | Tenants seeded at start-up with their Retrieval and Memory configuration. |
| `Distribution:SeedRagCollections:{tenantId}` | `<tenantId>-docs` | Name of the RAG collection seeded for a tenant. The Retrieval workers refuse a collection the control plane does not list. |
| `Modules:distribution-target-*` | loopback endpoints and public placeholder tokens | The worker targets (`retrieval` `cluster-a` and `cluster-b`, `memory` `cluster-a`). The checked-in tokens are placeholders for local use only. |

Environment form of a setting: `ConnectionStrings__Qdrant`.

## Endpoints

| Route | Purpose |
| --- | --- |
| `GET /api/admin/runtime/overview` and `/overview/{tenantId}` | Runtime overview of all or one seeded tenant. |
| `GET /api/admin/distribution/targets/{capability}` | Registered worker targets of a capability. |
| `GET` and `PUT /api/admin/distribution/bindings/{tenantId}/{capability}` | Read or change the target a tenant is bound to. |
| `POST /api/demo/retrieval/{tenantId}/ingest` and `/search` | Ingest and search through a Retrieval worker. |
| `POST /api/demo/memory/{tenantId}/rank` | Rank memory results through the Memory worker. |

There is no `/health` endpoint. The sample is a demonstration of routing and package boundaries, not a production control plane.

## Related

[Distributed sample guide](../../docs/examples/distributed.md), [Distribution](../../docs/distribution/index.md), [example index](../../docs/examples/index.md). The workers are [`Lari.Samples.RetrievalModuleWorker`](../Lari.Samples.RetrievalModuleWorker/README.md) and [`Lari.Samples.MemoryModuleWorker`](../Lari.Samples.MemoryModuleWorker/README.md); the client is [`Lari.Samples.DistributedConsoleClient`](../Lari.Samples.DistributedConsoleClient/README.md).
