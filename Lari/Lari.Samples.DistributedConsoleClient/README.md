# Lari.Samples.DistributedConsoleClient

A console client for the distributed sample. It reports the seeded tenant overview, ingests three deterministic documents, searches the vector store and ranks synthetic memory results, all through the control plane. It needs a running [control plane](../Lari.Samples.ControlPlaneHost/README.md) and workers; the [distributed sample guide](../../docs/examples/distributed.md) has the one-command smoke script and the Docker Compose topology that start them.

## Run

From the repository root, with the control plane and workers running:

```bash
dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:15080 --tenant tenant-a
```

| Option | Environment variable | Default | Meaning |
| --- | --- | --- | --- |
| `--base-url` | `LARI_CONTROL_PLANE_URL` | `http://localhost:15080` | REST address of the control plane. |
| `--tenant` | `LARI_TENANT_ID` | `tenant-a` | Seeded tenant to act as. |
| `--collection` | `LARI_COLLECTION` | `<tenant>-docs` | Collection to ingest into and search. The Retrieval worker refuses a name the control plane does not list for the tenant. |
| `--allow-insecure` | none | off | Skips certificate validation for a local TLS demo; never use it elsewhere. |

With the Docker Compose topology the REST port is `8080` instead of `15080`. The Retrieval results are only shared between the two Retrieval workers when they use the same Qdrant instance.

## Related

[Distributed sample guide](../../docs/examples/distributed.md), [example index](../../docs/examples/index.md).
