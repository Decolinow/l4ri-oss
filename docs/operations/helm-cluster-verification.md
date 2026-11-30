← [Operations and deployment](index.md)

# Helm cluster verification (k3d)

How to run the application chart on a disposable multi-node k3d cluster and check what a render cannot show: rollout, persistence across restarts, the NetworkPolicies, MongoDB TLS and the application user, backup and restore, the real-test suites and the bundled observability stack. The commands below are wrapped by `scripts/verify-l4ri-cluster.sh`, which prints every command before it runs it and writes a report folder you choose. Nothing touches an existing host; the cluster is deleted at the end.

## Before you start

- **Memory.** A cluster of one server and two agents with the whole stack (MongoDB, Qdrant, Neo4j, Redis, the API, the web console, Loki, Prometheus, Grafana, Tempo and the k3s system pods) needs about 8 to 10 GiB in total (the chart requests add up to about 4.3 GiB with one API replica and 5.1 GiB with two, see [Resource sizing](resource-sizing.md)). Give the Docker host at least 12 GB; `verify-l4ri-cluster.sh up` stops with a message when it reports less than about 11 GiB (`L4RI_VERIFY_MIN_MEMORY_KB` lowers the check).
- **Tools.** A Linux Docker host, `k3d`, `kubectl`, `helm`, `jq`, Node.js and a clone of the repository on that host's own file system. `scripts/verify-l4ri-cluster.sh` pins the k3s image it creates.
- **Keys are entered by you in the admin console**, never in a file or an argument: a chat provider (Anthropic in the examples) and an embedding provider (Google Gemini). The chart's `defaults.yaml` pins OpenRouter; the cluster uses its own profile, [`values-examples/k3d-verification.yaml`](../../helm/l4ri-app/values-examples/k3d-verification.yaml), which leaves the default agent automatic, embeds with `google-gemini` at 1536 dimensions, registers the offline `local-echo` provider, raises the run rate limit to 600 per minute, keeps the NetworkPolicies on and points the web console at `http://localhost:8080`.

## The commands

```sh
export TAG="$(git rev-parse --short=8 HEAD)" OUT="$HOME/l4ri-verify-$(date -u +%Y%m%d)"

bash scripts/verify-l4ri-cluster.sh up      --out "$OUT" --tag "$TAG"   # build and import the images, create the cluster l4ri-verify (one server, two agents)
bash scripts/verify-l4ri-cluster.sh install --out "$OUT" --tag "$TAG"   # helm install: defaults + k3d-verification + observability + mongodb-backup

export KUBECONFIG="$OUT/kubeconfig"                                     # the kubeconfig stays in $OUT, never in the default locations
kubectl -n l4ri port-forward svc/l4ri-api 8080:8080 &
kubectl -n l4ri port-forward svc/l4ri-frontend 3000:80 &

LARI_BOOTSTRAP_USER=... LARI_BOOTSTRAP_PASSWORD=... node scripts/real-tests/bootstrap.mjs --url http://localhost:8080
# enter the provider keys in the console (Administration, Platform setup, System, Modules, Configure), then:
export LARI_TEST_USER=... LARI_TEST_PASSWORD=...
node scripts/real-tests/run.mjs --url http://localhost:8080 --suite smoke
node scripts/real-tests/run.mjs --url http://localhost:8080 --suite persistence --phase prepare
kubectl -n l4ri rollout restart deployment/l4ri-api statefulset/l4ri-mongodb      # then wait for ready
node scripts/real-tests/run.mjs --url http://localhost:8080 --suite persistence --phase verify

bash scripts/verify-l4ri-cluster.sh netpol            --out "$OUT"     # the matrix; $OUT/03-netpol.txt
bash scripts/verify-l4ri-cluster.sh netpol --control  --out "$OUT"     # the positive control: policies off, every cell must connect
node scripts/real-tests/run.mjs --url http://localhost:8080 --suite all --provider anthropic --exclude-provider openrouter \
  --embedding-module google-gemini --allow-tenant-mode-change

bash scripts/verify-l4ri-cluster.sh resources --out "$OUT" --profile idle                      # 15 minutes
bash scripts/verify-l4ri-cluster.sh resources --out "$OUT" --profile load5                     # 10 minutes of local-echo runs from 5 clients
bash scripts/verify-l4ri-cluster.sh resources --out "$OUT" --profile load20                    # and from 20
bash scripts/verify-l4ri-cluster.sh down --out "$OUT"                                          # delete the cluster
```

`resources --profile NAME --seconds N --with COMMAND` samples while any other command runs (for example the full-corpus RAG ingestion: `--suite rag --corpus full`). The samples go to `$OUT/resources-<profile>.csv`; summarise them with `node scripts/observability/summarize-resources.mjs`. The load helper `scripts/load-local-echo-runs.mjs` can also be run alone (`--url`, `--clients N`, `--seconds S`, `--agent`); it logs in once, creates a `local-echo` agent when none is named, and prints runs, failures, `429` answers and the p50 and p95 latency.

## What the run checks

1. **Rollout.** Every StatefulSet and Deployment rolls out; zero restarts after 10 minutes; the `mongodb-init` init container ran on a fresh and on a reused volume (`kubectl -n l4ri rollout restart statefulset/l4ri-mongodb`); `/health/ready` and `/api/lari/status` answer 200.
2. **Bootstrap, smoke and persistence.** The commands above; the markers written before the restart survive it.
3. **NetworkPolicy.** `netpol` probes every store and observability service with a `busybox:1.37.0` pod from three callers (labelled like the API, an unlabelled pod of the same namespace, a pod of another namespace), each on the same node as the target and on another node. The API-labelled caller reaches MongoDB, Qdrant (gRPC `6334`, not REST `6333`), Neo4j, Redis, Loki, Prometheus and Tempo; the others time out; Grafana admits its namespace; the API port `8080` is open to all; the metrics port `9464` is closed to all three. The Grafana pod must reach Loki, Prometheus and Tempo. Every `deny` cell must time out and every `allow` cell must connect; `--control` reinstalls with `networkPolicy.enabled=false`, where every cell must connect, which proves the cluster would have shown a missing policy. k3s enforces NetworkPolicy with its embedded controller, so the result holds for this cluster and these versions, not for any managed CNI.
4. **MongoDB.** TLS is enforced, the application user `lari_app` cannot create users or read other databases, a backup (`kubectl -n l4ri create job --from=cronjob/l4ri-mongodb-backup backup-now`) restores into a scratch database following the [backup and restore runbook](mongodb-backup-restore.md).
5. **Real-test suites** against the cluster (the `--suite all` command above; a few hundred thousand tokens in total, a small cost at current model prices).
6. **Observability stack.** Every pod ready, Grafana by port-forward, the dashboards, trace and log audits in [the observability tools](../../scripts/observability/README.md) after the suites.
7. **Failure drills.** Delete the API pod during a run, delete MongoDB (readiness turns false and recovers), fill the API volume, an image pull error (the rollout stays on the old pod).

Resources are measured per profile (idle 15 minutes, the functional suites, 5 and 20 concurrent `local-echo` clients for 10 minutes, a full-corpus RAG ingestion and a retrieval burst); requests are the p95 plus 20 percent and limits the maximum plus 50 percent, applied to `helm/l4ri-app/values.yaml` afterwards, then the heaviest profile is run again to confirm no OOM kill and an API throttling ratio under 5 percent. Record the k3s version, the embedded controller line (`docker logs k3d-l4ri-verify-server-0 2>&1 | grep -i "network policy"`) and the result of every cell; a result from one laptop is a starting point, not capacity. To include OpenRouter, give it credit with a spend cap and run the suites without `--exclude-provider openrouter`.

## The infra chart's Redis password

`helm/l4ri-infra` always starts Redis with a password. The chart generates 32 letters and digits once, keeps them across upgrades in the Secret `<redis>-auth` (`l4ri-redis-auth` in the local profile), and the local scripts read the value from there. `scripts/smoke-l4ri-infra-cluster.sh` reads the Secret, expects `NOAUTH` for a client without the password and `PONG` with it; `scripts/install-l4ri-infra-local.sh` prints the command that reads it. See the [infra chart README](../../helm/l4ri-infra/README.md).
