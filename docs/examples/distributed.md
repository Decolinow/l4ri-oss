← [Examples](index.md) · [Documentation home](../README.md)

# Distributed control-plane sample

This sample runs a control plane, two Retrieval workers and a Memory worker as separate processes. Retrieval uses one shared Qdrant instance because process-local in-memory vector stores cannot share ingested documents. The sample demonstrates request routing and package boundaries; it is not a production deployment template.

```mermaid
flowchart LR
    CLIENT["Console client<br/>HTTP :8080"] --> CP["ControlPlaneHost<br/>REST :8080 · gRPC :5000"]
    CP -->|"InvokeModule"| RET["Retrieval worker A<br/>gRPC :5000"]
    CP -->|"InvokeModule"| RETB["Retrieval worker B<br/>gRPC :5000"]
    CP -->|"InvokeModule"| MEM["Memory worker<br/>gRPC :5000"]
    CP -->|"seed collections"| QD["Shared Qdrant<br/>gRPC :6334"]
    RET --> QD
    RETB --> QD
    RET -->|"QueryControlPlane"| CP
```

Each process has a project README: the [control plane host](../../Lari/Lari.Samples.ControlPlaneHost/README.md), the [Retrieval worker](../../Lari/Lari.Samples.RetrievalModuleWorker/README.md), the [Memory worker](../../Lari/Lari.Samples.MemoryModuleWorker/README.md) and the [console client](../../Lari/Lari.Samples.DistributedConsoleClient/README.md).

The sample uses in-memory catalogs, deterministic embeddings and a shared Qdrant vector store. It does not require MongoDB, Kafka or an LLM provider. Agent runs executing across nodes (the exclusive lease, cross-node cancellation, approval resume and recovery of an abandoned run) are not part of this sample; see the [resilient runs example](resilient-runs.md). `appsettings.json` contains placeholder service tokens solely to make the local demo easy to start. The process-local in-memory vector store remains useful for tests, but cannot back Retrieval across separate processes.

## Option 1: run locally

From the repository root, run the smoke script:

```powershell
./scripts/smoke-distributed.ps1
```

The script builds the solution once, starts an isolated temporary Qdrant container unless `-QdrantUrl` is supplied, starts the control plane, two Retrieval workers and one Memory worker with separate HTTP/1.1 and h2c listeners, waits for Qdrant and all gRPC ports, binds `tenant-b` to the second Retrieval worker, runs the client against both tenants, and shuts down only the processes and container it started. Logs are written under the operating system's temporary directory. The local URLs are:

| Service | REST or client URL | gRPC URL |
| --- | --- | --- |
| Control plane | `http://localhost:15080` | `http://localhost:15000` |
| Retrieval worker A (`cluster-a`) | `http://localhost:15445` | `http://localhost:15443` |
| Retrieval worker B (`cluster-b`) | `http://localhost:15447` | `http://localhost:15448` |
| Memory worker | `http://localhost:15446` | `http://localhost:15444` |

To use hosts already running, pass `-NoLaunch` and their control-plane REST URL:

```powershell
./scripts/smoke-distributed.ps1 -NoLaunch -ControlPlaneUrl http://localhost:15080
```

When using `-NoLaunch`, the existing control plane and both Retrieval workers must already share the same Qdrant instance.

The console client can also be run directly after building the solution:

```bash
dotnet run --no-build --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:15080
```

The client reads `--base-url` (or `LARI_CONTROL_PLANE_URL`, default `http://localhost:15080`), `--tenant` (or `LARI_TENANT_ID`, default `tenant-a`) and `--collection` (or `LARI_COLLECTION`, default `<tenant>-docs`); `--allow-insecure` skips certificate validation for a local TLS demo and must not be used elsewhere. A Retrieval worker accepts only the collections the control plane lists for the tenant (the seeded one is `<tenant>-docs`), so another name is refused.

It reports the seeded tenant overview, ingests three deterministic documents, searches the vector store and ranks synthetic memory results.

## Option 2: Docker Compose

Build and start the same topology (including separate `cluster-a` and `cluster-b` Retrieval workers):

```bash
docker compose -f Lari/Samples/Distributed/docker-compose.yml up --build --detach
```

Compose starts containers before the applications finish starting. In a second terminal, wait until the seeded runtime overview responds; the sample control plane does not expose `/health`:

```bash
curl http://localhost:8080/api/admin/runtime/overview/tenant-a
```

After it responds, run the client against the published REST port:

```bash
dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:8080 --tenant tenant-a
```

To exercise the second Retrieval worker, bind `tenant-b` to `cluster-b` and run the client once for each tenant:

```bash
curl -X PUT http://localhost:8080/api/admin/distribution/bindings/tenant-b/retrieval -H 'Content-Type: application/json' -d '{"targetName":"cluster-b"}'
dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:8080 --tenant tenant-a
dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:8080 --tenant tenant-b
```

Stop the sample with:

```bash
docker compose -f Lari/Samples/Distributed/docker-compose.yml down
```

Compose starts an ephemeral Qdrant service with the control plane and workers. It publishes only the control-plane REST port on the host; the gRPC listener, Qdrant and workers stay on the private Compose network. No Kubernetes cluster is needed.

## Configuration and limits

The control plane configures targets under `Modules:distribution-target-retrieval-cluster-a` and `Modules:distribution-target-memory-cluster-a`. The workers configure their callback endpoint under `Modules:distribution-control-plane`. Compose overrides the target and callback endpoints with internal service names.

The checked-in `sample-cluster-a-token-local-demo-only` and `sample-memory-cluster-a-token-local-demo-only` values are public placeholders, not secrets. Each worker's default `ServiceToken` already matches its control plane target, so a bare `dotnet run` authenticates without overrides (a test keeps the two files aligned). They are 32 characters or longer because the control plane and the workers refuse a shorter `ServiceToken` at startup. Use strong per-target values from a secret manager for any shared environment. The sample uses cleartext HTTP/2 (h2c) and has no certificate validation, ingress controls or production secret management. Do not expose these listeners publicly. Configure TLS or mTLS, durable stores, externalized credentials, health probes, resource limits and network policy before adapting this topology for deployment.

The Dockerfiles require the repository root as build context so project references resolve. Compose supplies the correct context; if building manually, use the repository root and select the sample Dockerfile with `-f`.
