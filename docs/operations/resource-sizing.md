← [Operations](index.md)

# Resource sizing

The default requests and limits of the Helm charts (`helm/l4ri-app/values.yaml`, `helm/l4ri-infra/values.yaml`) come from a measurement of the running community stack. This page records the method, the numbers, the resulting table and the totals, and how to measure again. The Compose files (`Lari/Lari.AI.Api/compose*.yaml`) set no CPU or memory limits and no reservations; they are left that way so a local run is never killed or throttled by a guess. Only the Redis `--maxmemory` cap and the Neo4j heap and page cache (see below) bound memory there. Because of that, the Grafana panels that compare usage with the limit have no limit to draw on a Compose run.

## Measurement

- **Method.** `scripts/observability/monitor-resources.sh` sampled the containers of the community Compose stack (with the observability overlay) every 20 seconds for 4 hours 25 minutes: 3,883 samples per container. `scripts/observability/summarize-resources.mjs` reduced the CSV to average, 95th percentile and maximum. CPU is percent of one core, so 100 percent is 1000m.
- **Load.** One tenant, light data, a sequential test load (one run at a time). This is a floor, not a forecast, see the caveat below.

| Component | CPU average | CPU p95 | CPU maximum | Memory average | Memory p95 | Memory maximum |
|---|---|---|---|---|---|---|
| API | 1.9 % | 6 % | 110 % (startup) | 294 MiB | 346 MiB | 351 MiB |
| MongoDB | 12.9 % | 62 % | 118 % | 261 MiB | 379 MiB | 504 MiB |
| Neo4j | 2.5 % | 9 % | 100 % | 896 MiB | 985 MiB | 986 MiB (JVM heap) |
| Qdrant | 1.2 % | 5 % | 37 % | 234 MiB | 913 MiB | 918 MiB |
| Grafana | | | | | 102 MiB | 127 MiB |
| Loki | | | | | 70 MiB | 91 MiB |
| Prometheus | | | | | 93 MiB | 96 MiB |
| cAdvisor | | | | | 141 MiB | 144 MiB |
| Web frontend | | | | | 15 MiB | |
| Redis | | | | | 11 MiB | 12 MiB |

Notes on the figures:

- Qdrant's 913 MiB is the load of the collections right after a restart; the steady state is about 65 to 230 MiB.
- Neo4j was measured with the Compose heap of 512m and page cache of 256m, so its memory is the JVM, not the data.
- Prometheus grows with the number of series and with the retention (now 15 days, `observability.stack.prometheus.retention`).
- cAdvisor is a Compose container (`compose.observability.yaml`). The chart has no cAdvisor: Prometheus scrapes the kubelet's built-in cAdvisor through the API server when `observability.stack.prometheus.kubeletScrape.enabled` is true, so nothing is sized for it.
- Tempo was not part of the measurement; the earlier initial sizing is kept.

## Rules applied

The settings are generous, not tight, for the verification cluster (a 3-node k3d cluster on a Docker host with 12 GB and spare capacity):

- memory **request** about 1.3 to 1.5 times the p95; memory **limit** about 2 times the maximum, and at least 2 GiB for Qdrant and Neo4j (the API keeps 1 GiB and MongoDB gets 1.5 GiB because concurrent runs and the WiredTiger cache are not in this load);
- CPU **request** 2 to 3 times the p95 (MongoDB is held at 1 CPU: its p95 comes from start-up and ingest bursts, its average is 13 percent); CPU **limit** large enough for start-up bursts (API 2 CPU, MongoDB 2 CPU);
- the **sum of the requests** of the whole stack with observability stays at or below 60 percent of the 12 GiB of the VM and of a floor of 4 CPUs, so that at least 30 to 40 percent of the VM stays free for adjustments and for a second API replica.

Neo4j: heap 512m initial and 768m maximum, page cache 512m (chart values `neo4j.memory`). Heap plus page cache plus about 500 MiB of off-heap memory is about 1.8 GiB, inside the 2 GiB limit. Raise the three together with the limit. The Compose defaults (`LARI_NEO4J_HEAP_*`, `LARI_NEO4J_PAGECACHE`) are unchanged, because Compose has no limit to fit into.

MongoDB: `mongodb.wiredTigerCacheSizeGB` stays 0.5, which is a third of the 1.5 GiB limit.

Redis: `maxmemory` stays 64mb (single replica) and 512mb (replicated, the run event bus), with limits of 192Mi and 768Mi. The limit has to stay above `maxmemory` plus the buffers; see [Redis memory and event bus alerts](redis-alerts.md). The measured 11 MiB is the lock keys of a light load.

## Defaults of `l4ri-app`

Single replica, with the observability stack and Tempo (the `k3d-verification.yaml` and `observability.yaml` profile). CPU in millicores, memory in MiB.

| Component | CPU request | Memory request | CPU limit | Memory limit |
|---|---|---|---|---|
| API | 150m | 512 Mi | 2000m | 1024 Mi |
| MongoDB | 1000m | 512 Mi | 2000m | 1536 Mi |
| Neo4j | 250m | 1280 Mi | 1000m | 2048 Mi |
| Qdrant | 150m | 1280 Mi | 2000m | 2048 Mi |
| Redis | 50m | 96 Mi | 500m | 192 Mi |
| Web frontend | 50m | 64 Mi | 250m | 256 Mi |
| Loki | 100m | 128 Mi | 500m | 512 Mi |
| Prometheus | 100m | 192 Mi | 500m | 768 Mi |
| Grafana | 50m | 160 Mi | 500m | 384 Mi |
| Tempo | 50m | 128 Mi | 500m | 512 Mi |
| Total, single replica | 1950m | 4352 Mi | 9750m | 9280 Mi |
| Total, two API replicas | 2200m | 5216 Mi | 12000m | 11136 Mi |

The two-replica row follows `values-examples/replicated.yaml`: two API pods and two web pods (`replicaCount: 2`), and the Redis of the run event bus (`redis.eventBus.resources`: 100m and 384 Mi requests, 500m and 768 Mi limits) in place of `redis.resources`. The k3d profile (`k3d-verification.yaml`) and the replicated example override no resources, so both use these defaults.

Against the budget:

- single replica: requests 4352 Mi of the 7372 Mi (60 percent of 12 GiB) and 1950m of the 2400m (60 percent of 4 CPUs): 35 percent of the VM memory;
- two replicas: 5216 Mi (42 percent of 12 GiB) and 2200m.

Not in the sums: the k3s system pods (CoreDNS, metrics-server, the kubelets, about 0.5 to 1 GiB over three nodes), the `mongodb-init` container (50m and 128 Mi requests, run once before mongod), the optional `mongodb.backup` CronJob (50m and 128 Mi requests, 500m and 512 Mi limits, only while it runs), and the one-shot jobs. Limits are not reserved: the limit totals above are the worst case of every pod at its ceiling at once, which still fits 12 GiB for a single replica and is just under it for two. The requests are what the scheduler reserves. Spread over three nodes the requests also need to fit each node; the API anti-affinity in `replicated.yaml` is a preference, not a rule.

`values-examples/small.yaml` (single-node clusters, a laptop) is unchanged and stays below every default; a test checks that.

## Defaults of `l4ri-infra`

The same measurement sizes the infrastructure chart's MongoDB and Qdrant; Redis, Kafka and object storage were not measured and keep their earlier initial sizing.

| Component | CPU request | Memory request | CPU limit | Memory limit |
|---|---|---|---|---|
| MongoDB | 500m | 512 Mi | 2000m | 1536 Mi |
| Redis | 50m | 64 Mi | 500m | 512 Mi |
| Qdrant | 150m | 1280 Mi | 2000m | 2048 Mi |
| Kafka (embedded) | 250m | 512 Mi | 1000m | 1024 Mi |
| Object storage (embedded) | 250m | 512 Mi | 1000m | 1024 Mi |

`values-local.yaml` (the disposable k3d profile) raises some requests (MongoDB 500m and 1 GiB, Redis 250m and 512 Mi, Kafka 250m and 768 Mi) and gives Neo4j 1 CPU and 2 GiB through the upstream chart; its Qdrant block now matches the defaults above.

## Caveat

The figures are one tenant with light data and a sequential load. Treat them as a floor for a verification cluster, not a capacity plan.

- **Qdrant and Neo4j** memory grow with the data: the vectors (dimensions times points) for Qdrant, the graph and the page cache for Neo4j. Re-measure after loading a realistic corpus and raise the limit and, for Neo4j, `neo4j.memory` with it.
- **The API** grows with concurrent runs (contexts, streams, tool output) and with the number of tenants loaded; add replicas (see [the replicated example](../../helm/l4ri-app/values-examples/replicated.yaml)) before raising the limit far.
- **Prometheus** grows with the number of series and the retention; Loki with the log volume and its 7 days of retention.
- **MongoDB** CPU follows ingestion and queries; its working set follows the WiredTiger cache.
- The charts render and lint offline: `scripts/validate-l4ri-app.sh` and `scripts/validate-l4ri-infra.sh` pass (the second one checks that every container, the bootstrap Jobs included, has requests and limits), next to `scripts/tests/helm-resources.test.mjs`.

## Measuring again

On Compose:

```bash
scripts/observability/monitor-resources.sh --project lariaiapi --interval 20 --output resources.csv
node scripts/observability/summarize-resources.mjs resources.csv
```

On a cluster:

```bash
scripts/observability/monitor-resources.sh --kubectl --namespace l4ri --interval 20 --output resources.csv
node scripts/observability/summarize-resources.mjs resources.csv --json
```

Run it through an idle period, the load of interest and a restart, so that the maximum includes the start-up peaks. Read the p95 and the maximum, apply the rules above, and change `values.yaml`; `node --test scripts/tests/helm-resources.test.mjs` then checks that every workload still has requests and limits, that requests stay below limits and inside the budget, and that this page quotes the totals (update the two total rows when the values change). The k3d run of [Helm cluster verification](helm-cluster-verification.md) (`verify-l4ri-cluster.sh resources`) records the numbers on the real cluster.
