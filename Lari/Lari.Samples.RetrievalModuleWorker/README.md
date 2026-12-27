# Lari.Samples.RetrievalModuleWorker

A Retrieval module worker of the distributed sample: it serves remote RAG work (ingest and search) for the control plane over gRPC, with deterministic embeddings so no model provider is needed. It accepts only the collections the control plane lists for the tenant of the call and refuses any other name. The topology is described in the [distributed sample guide](../../docs/examples/distributed.md).

## Run

From the repository root:

```bash
dotnet run --project Lari/Lari.Samples.RetrievalModuleWorker
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `Lari:HttpPort` | `15445` | REST listener. |
| `Lari:GrpcHttp2Port` | `15443` | Cleartext HTTP/2 (h2c) gRPC listener, for local use only. |
| `ConnectionStrings:Qdrant` | empty | Set it to the same Qdrant the control plane uses. Empty keeps a process-local vector store, so documents ingested through one worker are not visible to another. |
| `Modules:distribution-control-plane:TargetName` | `cluster-a` | The target this worker answers for. |
| `Modules:distribution-control-plane:ServiceToken` | `sample-cluster-a-token-local-demo-only` | Public placeholder that matches the control plane's `cluster-a` target; use strong values from a secret manager anywhere else. |

A second worker (`cluster-b`) is the same project started with another target name, token and ports; the smoke script and the Compose file do this for you.

## Related

[Distributed sample guide](../../docs/examples/distributed.md), [Distribution](../../docs/distribution/index.md), [`Lari.Samples.ControlPlaneHost`](../Lari.Samples.ControlPlaneHost/README.md), [example index](../../docs/examples/index.md).
