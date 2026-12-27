← [Operations](index.md)

# Replicated install: the shared workspace volume

An API release with more than one pod (`replicaCount` above 1, or autoscaling) shares its state through MongoDB or PostgreSQL, Redis and one
volume that every pod mounts. This page covers the volume, the chat input quota that lives with it and the retention sweeps that run on it. The
Redis, run event and budget hold side is in [Persistence](../persistence/index.md#several-replicas) and in the
[chart guide](../../helm/l4ri-app/README.md#replicas).

The chart is checked at source level (`scripts/tests/helm-shared-workspace.test.mjs`) and `scripts/validate-l4ri-app.sh` renders it where Helm is installed.
[Helm cluster verification](helm-cluster-verification.md) describes a multi-node run on k3d.

## What lives where

Four storage usages stay on local disk by design, because tools and child processes open the files by path. A replicated release puts them as follows:

| Area | Where | Replicated |
| --- | --- | --- |
| `agent-files`: uploads, run attachments, saved long chat messages and their metadata | `api.config.workspacePath` (default `/var/lib/lari/workspace`) | the shared `ReadWriteMany` volume |
| `tool-output` | `<workspacePath>/.lari-temp/tool-output` | the same volume: a tool result is read later by `read_file`, possibly on another pod |
| `cli-sessions`: sealed, resumable CLI sessions | `Runtime:CliAgents:SessionsRoot` (chart default `<workspacePath>/cli-sessions`) | the same volume, so a session resumes on any pod |
| `cli-workspace`: the directory of one CLI attempt | `Runtime:CliAgents:WorkspaceRoot` (chart default `/var/lib/lari/cli`) | per pod, an `emptyDir`: an attempt runs on one pod and a child process works in the folder directly, never on the network volume |
| the `storage-local` provider root | `api.config.storageRootPath` | a `ReadWriteMany` volume too, or `api.storage.objectStorageOnly=true` with `api.storage.persistence.enabled=false` when every storage usage is bound to S3, Azure Blob or GCS |
| the data protection key ring | `<workspacePath>/.dataprotection` | the shared workspace volume (`api.config.dataProtection.keysPath` overrides it) |

The workspace volume has no object-storage exception: the chart refuses a replicated release whose workspace claim is not `ReadWriteMany` (or
`singleNodeCluster`), whose `existingClaim` does not declare `existingClaimAccessMode: ReadWriteMany`, or whose workspace is switched off.

## Amazon EKS with EFS

[`values-examples/eks-efs.yaml`](../../helm/l4ri-app/values-examples/eks-efs.yaml) is the profile. Render it and run the write test below on your cluster before relying on it.

1. Install the EFS CSI driver add-on. Create the file system and a mount target in the VPC, in every availability zone that runs an API pod.
2. Create the storage class once (cluster administrator):

   ```yaml
   apiVersion: storage.k8s.io/v1
   kind: StorageClass
   metadata: { name: efs-sc }
   provisioner: efs.csi.aws.com
   parameters:
     provisioningMode: efs-ap
     fileSystemId: fs-0123456789abcdef0
     directoryPerms: "775"
     basePath: /lari
   ```

3. Install with the profile: `helm install lari ./helm/l4ri-app -f helm/l4ri-app/values-examples/eks-efs.yaml --set api.image.tag=... --set web.image.tag=...`.
   The profile asks for a `ReadWriteMany` claim of class `efs-sc` (EFS is elastic: the size is required by the claim and not enforced), turns the storage-local
   volume off and declares that every storage usage is bound to S3.
4. Write test, from every replica (the pod user needs write access: the access point must grant group `1654` or a mode the pod user can write):

   ```sh
   for pod in $(kubectl get pods -l app.kubernetes.io/component=api -o name); do
     kubectl exec "$pod" -- sh -c 'echo ok > /var/lib/lari/workspace/.write-test-$$ && cat /var/lib/lari/workspace/.write-test-$$ && ls /var/lib/lari/workspace | head -3'
   done
   ```

EFS is NFS: a file read costs a network round trip, directory listings of large trees are slow, and close-to-open consistency applies, so a file written
on one pod is visible to another when the writer closed it and the reader opens it afterwards (the host reads saved files after they are written and closed).
CLI child processes never work on it. Measure the latency of tools that read saved files on your cluster. EFS is regional, so the
volume is a single failure domain that an NFS server pod is not. Other `ReadWriteMany` providers (an NFS provisioner, CephFS, Azure Files) use the same values with
another `storageClassName`; an operator-owned claim uses `existingClaim` and `existingClaimAccessMode: ReadWriteMany`.

A single-node cluster (k3d with one node, a laptop) may keep a `ReadWriteOnce` claim: set `api.workspace.persistence.singleNodeCluster=true` and
`api.storage.persistence.singleNodeCluster=true` to acknowledge that every replica runs on that node.

## Upgrading an existing install

The workspace path (`api.config.workspacePath`) has its own claim, separate from the storage root. A replicated release uses the same names and only
asks for a `ReadWriteMany` claim, so changing an existing claim from `ReadWriteOnce` to `ReadWriteMany` means a new claim: there is no automatic migration. Either
keep the files by pointing `existingClaim` (with `existingClaimAccessMode: ReadWriteMany`) at a claim you copied them to, or accept that the workspace starts empty (it
holds temporary files and saved long chat messages, which expire anyway; a conversation that still refers to a saved message shows it as expired). The key ring moves to
`<workspacePath>/.dataprotection`; a release that already had a key ring elsewhere keeps it with `api.config.dataProtection.keysPath`.

## The chat input quota

The caps on saved long chat messages (`Lari:Chat:MaxLargeInputBytesPerSession`, `MaxLargeInputBytesPerUser`, `MaxLargeInputFilesPerSession`) are counted in the quota
store of the persistence provider when there is one: `Lari:Chat:QuotaStore` is `auto` by default, which picks the atomic store of MongoDB (collection `chat_input_usage`) or
PostgreSQL (table `lari_chat_input_usage`), so two replicas cannot together pass a cap. `local` counts per process and is refused by the chart and by the host when
replicas run. Details and limits: [Long input as a file](../runtime/long-chat-input.md#storage-caps).

## The access cache

With Redis configured the effective access of a user is cached and every replica is told about a change through Redis ([details and guarantees](../persistence/index.md#access-cache-redis)). Nothing has to be configured: `Lari:Access:Cache:Mode` `auto` turns it on with `ConnectionStrings:Redis`. What matters per replica:

- Every replica must have the **same** `LARI_ENCRYPTION_KEY` (the integrity key of the cached values derives from it) and the same Redis. A replica with another key treats every entry of the others as tampered and reads the stores, unless the other key is listed in `LARI_ENCRYPTION_PREVIOUS_KEYS` (see [Rotating the encryption key](index.md#rotating-the-encryption-key)).
- The Redis user needs `GET`, `SET`, `EVAL`, `TIME`, `PUBLISH` and `SUBSCRIBE` on the `lari:acp:*` keys and the `lari:acp:inval` channel; with a Redis ACL that restricts channels, allow it. TLS and the password come from the connection string like every other Redis use.
- The chart exposes the keys as `api.config.accessCache.mode`, `l2TtlSeconds`, `l1TtlSeconds`, `l1MaxEntries`, `redisTimeoutMilliseconds`, `circuitOpenSeconds` and `strict` (environment `Lari__Access__Cache__Mode`, `__L2TtlSeconds`, `__L1TtlSeconds`, `__L1MaxEntries`, `__RedisTimeoutMilliseconds`, `__CircuitOpenSeconds`, `__Strict`), with the host defaults (`auto`, 30, 5, 10000, 150, 10, `false`); an untouched release renders none of them, and the render refuses an out-of-range value or `mode: redis` without a Redis. The Compose file maps them as `LARI_ACCESS_CACHE_*`. Use `strict: true` when a revoked access must never outlive the request that revoked it, at the price of write requests failing (`503 access_cache_unavailable`) while Redis is down.
- **Time bounds.** A revocation reaches the other replicas at once through the invalidation channel. If a replica misses the message it keeps an entry for at most `L1TtlSeconds` (5 s by default, at most 30). If Redis could not take the invalidation at all, an entry in Redis can live for at most `L2TtlSeconds` (30 s by default, at most 300) plus that L1 time, until the remembered invalidation is flushed after the circuit closes. The alert `LariAccessCacheInvalidationFailing` fires on exactly that case ([Redis alerts](redis-alerts.md#access-cache-rules)).
- **Redis requirement.** A replicated release has Redis anyway (the chart insists), so `auto` is `redis`. `mode: process` with several replicas is accepted by the host and the chart, but then every access change can be served stale by the other replicas for up to `L1TtlSeconds`; `mode: off` closes that window at the price of three store reads per request.
- **Metrics and alerts.** `lari.access.cache.*` ([metrics](../observability/index.md#access-cache-metrics)), the **Access cache** section of the API and platform dashboard and the four `lari-access-cache` rules cover fallbacks, tamper, failed invalidations and a replica that cannot subscribe.
- Without Redis the cache is in the process (`auto` selects it). The replicated mode already requires Redis; if you run several instances without declaring it, a revoked access lives on the other instances for up to `L1TtlSeconds` (5 s by default). The host logs a warning at start and `host.accessCache.note` of the system status says so. Set `Strict=true` or `Mode=off` to close the window.

## The module enablement and configuration read cache

The module enablement and configuration stores sit behind a short in-process read cache (`api.config.moduleStoreCache.enabled` and `ttlSeconds`; environment `Lari__Modules__StoreCache__Enabled` and `__TtlSeconds`; Compose `LARI_MODULE_STORE_CACHE_ENABLED` and `LARI_MODULE_STORE_CACHE_TTL_SECONDS`; defaults `true` and `5`). It has no cross-replica invalidation: a write is visible at once on the pod that made it, and on the other pods within `ttlSeconds`. That TTL is therefore the longest a module an administrator disabled, or a changed module parameter, keeps working on another replica. The host does not bound the value; the chart accepts 0 to 300 (0, or `enabled: false`, reads the stores on every call, which costs the database reads described in [Store read patterns](performance-and-log-levels.md)). Keep it at 5 unless you have measured the database load.

## Rate limits across replicas

`api.config.rateLimiting.store` (`Lari__RateLimiting__Store`, Compose `LARI_RATE_LIMIT_STORE`) is `process` by default: every pod counts its own windows, so a limit of 30 admits up to 30 per pod. `redis` keeps the windows in the Redis of the release (the Redis store is part of the `Lari.AI.Hosting` package, so any host built on it can choose it too), at the price of one Redis round trip per limited request; when Redis does not answer within 50 ms the pod judges the request itself and counts `lari.ratelimit.fallback`. The chart refuses `redis` without a Redis.

## Retention sweeps on a shared folder

The four retention sweeps (agent uploads, saved long chat messages, tool output, the CLI workspace and sessions) run in every replica against the same folders. Every delete
goes through one helper (`SharedFolder.TryDelete`): a file or folder another replica removed first is "already gone", not an error that ends the pass; a file that is younger
than the retention is checked again just before it is deleted; and a file another process holds open (a sweeper on another pod, a tool reading it) is taken under an exclusive
lease and left for the next pass when the lease is refused. A directory removed by two sweepers at once may be counted by both; the removals still happen once and nothing fails.
How well the exclusive lease works across pods depends on the file system honouring open sharing modes (NFS advisory locks): the retention rule (`older than` after a recheck) is what
keeps a young file safe in every case.

## Object storage in front of the workspace

A copy-in and copy-out layer over object storage (a local cache per pod, write-through, for the two areas whose objects are read rarely: uploads and tool output) would remove the need for a
network volume for those two. The product does not provide such a layer: the workspace volume above is the baseline, and `cli-workspace` would stay per pod and `cli-sessions` on the
shared volume in any design.

## Checks

```sh
helm template l4ri helm/l4ri-app -f helm/l4ri-app/values-examples/eks-efs.yaml | grep -A3 "accessModes"      # ReadWriteMany
helm template l4ri helm/l4ri-app -f helm/l4ri-app/values-examples/defaults.yaml --set replicaCount=2 2>&1 | grep "api.workspace.persistence.accessModes"   # the render fails
node --test scripts/tests/helm-shared-workspace.test.mjs                                                       # source-level, no Helm
dotnet test --project Lari/Lari.AI.ContractTests/Lari.AI.ContractTests.csproj --filter-class "*LargeInputQuota*"     # the Docker-backed classes skip without a database
```

## Trying two replicas on a local cluster

`bash scripts/k3d-replicas.sh` creates a disposable k3d cluster with one server and two agents, installs a user-space NFS provisioner that offers a `ReadWriteMany` volume, installs `helm/l4ri-app` with the `k3d-verification`, `observability` and `replicated` value files (two API replicas) and prints the commands of fourteen checks for you to run (it never judges a check). Subcommands: `up` (build and import the images, create the cluster), `nfs`, `install`, `scenarios` (all commands, or `--scenario N` for one) and `down` (delete the cluster; the output folder stays). Options: `--cluster NAME` (default `l4ri-replicas`, must start with `l4ri-`), `--namespace`, `--release`, `--out DIR`, `--tag`, `--no-build`, `--no-test` (skip the two-pod write test of `nfs`), `--single-node` (a `ReadWriteOnce` workspace on one node, for a host where the NFS provisioner does not work) and `--dry-run` (print the commands and run none). It needs a Linux Docker host with about 12 GB of memory for Docker, `k3d`, `kubectl` and `helm`; `scripts/verify-l4ri-cluster.sh` (see [Helm cluster verification](helm-cluster-verification.md)) is the single-replica baseline to pass first. `bash scripts/tests/k3d-replicas.test.sh` checks the printed commands without a cluster.
