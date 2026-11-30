# Lari.Samples.MemoryModuleWorker

A Memory module worker of the distributed sample: it serves remote memory ranking for the control plane over gRPC, using the Runtime fusion ranker. It needs no external service and no model provider. The topology is described in the [distributed sample guide](../../docs/examples/distributed.md).

## Run

From the repository root:

```bash
dotnet run --project Lari/Lari.Samples.MemoryModuleWorker
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `Lari:HttpPort` | `15446` | REST listener. |
| `Lari:GrpcHttp2Port` | `15444` | Cleartext HTTP/2 (h2c) gRPC listener, for local use only. |
| `Modules:distribution-control-plane:TargetName` | `cluster-a` | The target this worker answers for. |
| `Modules:distribution-control-plane:ServiceToken` | `sample-memory-cluster-a-token-local-demo-only` | Public placeholder that matches the control plane's memory target, so the worker starts without any override; use strong values from a secret manager anywhere else. |

## Related

[Distributed sample guide](../../docs/examples/distributed.md), [Distribution](../../docs/distribution/index.md), [`Lari.Samples.ControlPlaneHost`](../Lari.Samples.ControlPlaneHost/README.md), [example index](../../docs/examples/index.md).
