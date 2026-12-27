# L4ri Community application chart

`l4ri-app` deploys the generic HTTP API and web host. It has no domain-specific,
Kafka or object-storage installation templates; those belong to the infrastructure
chart or are managed separately by the operator. For test clusters it can also
install a small Loki, Prometheus, Grafana and Tempo with provisioned dashboards (off by
default, see [Observability](#observability)).

## Standalone installation

Build the API and web images from this repository (`bash scripts/build-l4ri-images.sh` prints
the tags, see [scripts/README.md](../../scripts/README.md)), then install with immutable tags
and the browser-reachable API URL. Rendering fails when `api.image.tag` or `web.image.tag` is
empty:

```sh
helm upgrade --install l4ri ./helm/l4ri-app \
  --set-string api.image.tag=replace-with-api-build-tag \
  --set-string web.image.tag=replace-with-web-build-tag \
  --set-string web.config.apiUrl=https://api.example.com \
  --set-string api.config.frontendBaseUrl=https://app.example.com \
  --set-string api.config.allowedHosts=api.example.com \
  --set web.ingress.enabled=true \
  --set-string web.ingress.className=nginx \
  --set-string 'web.ingress.hosts[0].host=app.example.com' \
  --set-string 'web.ingress.hosts[0].paths[0].path=/' \
  --set-string 'web.ingress.hosts[0].paths[0].pathType=Prefix'
```

The example enables only the web Ingress. `web.config.apiUrl` is read by browsers, so the API
must also be reachable at that address, for example through `api.ingress` (which requires at
least one host) or an operator-managed route. The browser connects to the run hub
(`/hubs/lari/runs`) with WebSockets only and no negotiate request, so the route to the API must
allow WebSocket upgrades (ingress-nginx does by default; a proxy that strips the `Upgrade` and
`Connection` headers breaks live run events) and no session affinity is needed with several replicas.

### Try it on a local k3d cluster

To try the charts without an Ingress controller or public host names, use a disposable k3d cluster
(Docker, `k3d`, `kubectl` and `helm` are listed in the root README). Traefik and the service load
balancer are disabled because the chart does not need them; the cluster is created without touching
your default kubeconfig. Run from the repository root:

```sh
bash scripts/build-l4ri-images.sh                      # prints the tags; the default tag is the commit id
TAG=$(git rev-parse HEAD)                              # clean checkout; otherwise use the printed tag
k3d cluster create l4ri-local --servers 1 --agents 0 --kubeconfig-update-default=false \
  --kubeconfig-switch-context=false --k3s-arg "--disable=traefik@server:0" \
  --k3s-arg "--disable=servicelb@server:0" --wait --timeout 3m
k3d kubeconfig write l4ri-local -o ~/l4ri-local.kubeconfig && export KUBECONFIG=~/l4ri-local.kubeconfig
k3d image import lari-api:$TAG lari-oss-web:$TAG -c l4ri-local
bash scripts/install-l4ri-infra-local.sh --kubeconfig ~/l4ri-local.kubeconfig \
  --context k3d-l4ri-local --namespace l4ri-local --profile local
helm upgrade --install l4ri helm/l4ri-app --namespace l4ri-local \
  --set-string api.image.tag=$TAG --set-string web.image.tag=$TAG \
  --set mongodb.enabled=false \
  --set-string mongodb.external.uri=mongodb://l4ri-mongodb.l4ri-local.svc.cluster.local:27017 \
  --set api.storage.persistence.enabled=false --wait --timeout 5m
kubectl -n l4ri-local port-forward service/l4ri-api 18080:8080 &
kubectl -n l4ri-local port-forward service/l4ri-frontend 18081:80 &
curl -fsS http://127.0.0.1:18080/health/ready && curl -fsS http://127.0.0.1:18080/api/lari/status
```

This example points the API at the MongoDB of the `l4ri-infra` local profile. Without `l4ri-infra`, drop the two `mongodb.*` lines: the chart then deploys its own authenticated, persistent MongoDB (see [Persistence](#persistence-bundled-mongodb)).

The web page is then at `http://127.0.0.1:18081`. Its runtime API URL still names `http://localhost:8080`,
so for a browser session set `web.config.apiUrl` to the forwarded API address and
`api.config.frontendBaseUrl` to the forwarded web address. Remove everything with
`k3d cluster delete l4ri-local`.

The API listens on port 8080 and exposes `/health`, `/health/ready`,
`/health/live`, and `/api/lari/status`. The API startup and liveness probes use
`/health/live` and the readiness probe uses `/health/ready`; web readiness and
liveness use `/`. Paths and timings are chart values (`api.probes.*` and
`web.probes.*`); the table shows the defaults.

| Workload | Probe | Path | Initial delay | Period | Timeout | Failure threshold |
| --- | --- | --- | --- | --- | --- | --- |
| API | Startup | `/health/live` | Not set | 5 s | 5 s | 36 |
| API | Readiness | `/health/ready` | 15 s | 10 s | 5 s | 6 |
| API | Liveness | `/health/live` | 30 s | 20 s | 5 s | 6 |
| Web | Readiness | `/` | 10 s | 10 s | 5 s | 6 |
| Web | Liveness | `/` | 20 s | 20 s | 5 s | 6 |

The web container has no startup probe.

Behavior change: earlier chart versions probed `/api/lari/status` for all three
API probes. Liveness never depends on dependencies, and readiness runs only the
health checks tagged `ready`. The host registers only an always-healthy `self`
check by default, so the new readiness probe behaves like the old one until a
host adds dependency checks. To restore the old probes, set the path of each API
probe to `/api/lari/status`; without a credential that route answers HTTP 200
with `{"status":"up"}`, which only shows that the process serves requests, and
does not evaluate registered ASP.NET health checks. The generic `/health` routes are described in the
[host API guide](../../docs/web/host-api.md).
Local file storage is mounted at `/var/lib/lari/storage`; persistence is enabled
by default with a 5 Gi PVC. Disable it only when the selected API configuration
does not use local file storage. See [Storage and workspace volumes](#storage-and-workspace-volumes).

### Storage and workspace volumes

The API writes to two folders, each on its own volume:

| Folder | Value | What it holds | Volume |
| --- | --- | --- | --- |
| `/var/lib/lari/storage` | `api.config.storageRootPath` (`STORAGE_LOCAL_ROOT_PATH`) | the `storage-local` provider: durable objects (WhatsApp stores and media, generated and social media) | `api.storage.persistence` (claim `<release>-api-storage`) |
| `/var/lib/lari/workspace` | `api.config.workspacePath` (`Agent__WorkspaceDirectory`; the mount path of the workspace volume) | the agent workspace: uploaded chat files, saved long chat messages, tool output (files that expire after `Runtime:Tools:UploadRetentionHours`, `Runtime:Tools:OutputRetentionHours` and `Lari:Chat:LargeInputRetention`), and in a replicated release the data protection key ring and the sealed CLI sessions | `api.workspace.persistence` (claim `<release>-api-workspace`) |

`api.workspace.persistence` takes `enabled` (default `true`; `false` mounts an `emptyDir`, one pod only), `name`, `existingClaim` (use a claim that
exists, for example a `ReadWriteMany` one: nothing is created), `existingClaimAccessMode` (what that claim really offers, declared because the chart cannot read it
without a cluster), `storageClassName`, `accessModes` (default `ReadWriteOnce`), `size` (default `5Gi`), `subPath` (mount only a sub-folder of the
volume) and `singleNodeCluster` (acknowledges that every replica runs on one node). The mount path stays `api.config.workspacePath`; there is no second
name for it. The render fails when `workspacePath` is not absolute or is equal to, inside or a parent of `storageRootPath`: a
workspace inside the storage root would mix temporary files with durable objects, and one volume would hide the other. The API
host checks the same overlap (and the CLI workspace root and the data protection keys folder) at start.

**The workspace is the shared volume of a replicated release.** Tools and child processes open the workspace files by path, so object storage does not replace
it: with `replicaCount` above 1 the workspace claim must be `ReadWriteMany` (an EFS volume on EKS, an NFS, CephFS or Azure Files class elsewhere), or
an `existingClaim` with `existingClaimAccessMode: ReadWriteMany`, or `singleNodeCluster: true` when every replica runs on one node. The render fails
otherwise and names the key, together with the storage volume's problem when both are wrong. [values-examples/eks-efs.yaml](values-examples/eks-efs.yaml)
is an Amazon EKS profile, and [Replicated install](../../docs/operations/replicated-install.md) has the EFS setup, the write test and what
an object-storage copy layer would add (the chart does not provide one). With replicas the host spreads the key ring (`<workspacePath>/.dataprotection`) and the sealed CLI sessions
over that volume.

**CLI agents.** The image carries no CLI; `api.config.cliAgents.enabled` only renders `Runtime__CliAgents__Enabled`, `WorkspaceRoot` (`workspaceRoot`, default
`/var/lib/lari/cli`, a per-pod `emptyDir`: an attempt runs on one pod and a child process works in the folder directly, so it is never the network
volume) and `SessionsRoot` (`sessionsRoot`, default `<workspacePath>/cli-sessions`, which must be inside the workspace volume so a session resumes on any
pod). The profiles come from your own configuration.

**Upgrade from a chart that kept the workspace inside the storage volume.** The workspace now starts empty on its own volume. It holds
temporary files only, so nothing needs moving; the old `workspace/` folder on the storage volume is left for you to delete
(for example `kubectl exec` into the API pod and remove `/var/lib/lari/storage/workspace`).

**Object layout (`api.config.storage.*`).** Objects of the providers are stored as `<basePath>/<tenant folder>/<key>`:
`tenantPrefix` (`Modules__storage__TenantPrefix`: `auto`, `"true"` or `"false"`; default `auto`), `basePath` (a map from provider key
`local`, `aws-s3`, `azure-blob` or `gcp-gcs` to a relative path of letters, digits, `.`, `_` and `-` separated by `/`, at most 200
characters; rendered as `Modules__storage__<provider>__BasePath` only when not empty) and `ignoreExistingObjects` (a map such as
`{ aws-s3: "true" }` for a shared bucket). The first start records the layout in a marker object in the store; a later change of
these values, or objects already in the store that the layout would hide, make the API refuse to start with a message that lists the
ways out (the chart and Lari never move objects). See [Storage providers](../../docs/storage/providers.md#storage-layout-base-path-tenant-folder-and-the-layout-marker).

The encryption key is generated on first install and reused from the existing
Secret on Helm upgrade. Do not replace it after tenant secrets or MFA
credentials have been encrypted. Set `api.secrets.existingSecret` when another
release template owns the Secret; it must expose `LARI_ENCRYPTION_KEY`,
`ConnectionStrings__Mongo` for an external MongoDB (the bundled one needs no key here, see below; `ConnectionStrings__Redis` only if you supply your own Redis),
`Modules__neo4j__Password` when Neo4j is enabled,
`OpenTelemetry__Exporter__Otlp__Endpoint` when OTLP is enabled, and any other
optional provider keys enabled for this API. For deployed environments, prefer
this external Secret path so credential values are not stored in Helm release
values. The chart rejects combining `existingSecret` with inline credential
values. The name goes through `tpl`, so it may be a template, for example
`existingSecret: "{{ .Release.Name }}-api-secrets"`; a plain name is used as written.

The generated Secrets (this one, `<release>-mongodb-auth`, `<release>-neo4j-auth`, `<release>-qdrant-auth` and `<release>-redis-auth`) keep their values across
upgrades by reading the existing Secret with Helm's `lookup`, and carry `helm.sh/resource-policy: keep`
(`secrets.keepOnUninstall`, default `true`) so an uninstall does not delete them while the retained volumes still
depend on them. `lookup` returns nothing when the chart is only rendered and not installed (`helm template`, Argo CD,
Flux and other GitOps renderers), so every render would generate new random values and rotate them: with such a
renderer set `api.secrets.existingSecret`, `mongodb.auth.existingSecret`, `neo4j.auth.existingSecret` and `qdrant.auth.existingSecret` and manage
those Secrets yourself. When the credentials of the external Neo4j or Qdrant are given inline
(`api.secrets.neo4jPassword`, `api.secrets.qdrantApiKey`) they are written to this Secret for the endpoint the API
really uses, including `neo4j.external.uri` and `qdrant.external.host`.

## RAG stores and default modules

By default the chart deploys Qdrant (`qdrant.enabled`) and Neo4j Community (`neo4j.enabled`) as single-replica StatefulSets and wires the API to them, and the API enables its default modules for the first tenant. Pointing the API elsewhere switches the bundled store off for that service: the precedence is `api.config.modules.<qdrant|neo4j>` (explicit), then `qdrant.external.*` / `neo4j.external.*`, then the bundled service. The stores are only deployed when `api.enabled` is true.

| Value | Default | Effect |
| --- | --- | --- |
| `qdrant.enabled`, `neo4j.enabled` | `true` | Deploy the store and wire the API to it. |
| `qdrant.image`, `neo4j.image` | `qdrant/qdrant:v1.20.2`, `neo4j:2026.10.2-community` | Repository, tag and pull policy. |
| `qdrant.persistence`, `neo4j.persistence` | enabled, default class, `5Gi` | `enabled`, `storageClassName`, `size`; disabled means an `emptyDir`. |
| `qdrant.resources`, `neo4j.resources`, `neo4j.memory` | Qdrant requests 150m / 1280Mi, limits 2 CPU / 2Gi; Neo4j requests 250m / 1280Mi, limits 1 CPU / 2Gi; heap `512m`/`768m`, page cache `512m` | Pod resources and Neo4j memory (heap plus page cache plus about 500Mi off-heap fit inside the limit). |
| `neo4j.auth.existingSecret`, `neo4j.auth.passwordKey` | empty, `password` | Secret that holds the Neo4j password. Empty: the chart generates `<release>-neo4j-auth`, keeps it on upgrade (it needs the cluster, `helm template` generates a new one) and gives it to Neo4j and the API through `secretKeyRef`. The data volume keeps the password it first started with. |
| `qdrant.auth.enabled`, `.existingSecret`, `.apiKeyKey` | `true`, empty, `api-key` | The bundled Qdrant requires an API key (`QDRANT__SERVICE__API_KEY`) and the API sends it (`Modules__qdrant__ApiKey`, both through `secretKeyRef`; the health endpoints used by the probes stay open). Empty `existingSecret`: the chart generates `<release>-qdrant-auth` and keeps it on upgrade. The API reaches the bundled Qdrant over plain HTTP inside the cluster, so the chart sets `Modules__qdrant__AllowInsecureApiKey=true`; the NetworkPolicy below is what limits who can reach it. `api.secrets.qdrantApiKey` cannot be combined with the bundled Qdrant. |
| `networkPolicy.enabled` | `true` | One NetworkPolicy per bundled store: ingress to MongoDB (`27017`), Qdrant (gRPC `6334`), Neo4j (Bolt `7687`) and Redis (`6379`) only from this release's API pods. Egress is not restricted. It has no effect on a cluster whose CNI does not enforce NetworkPolicy: set `false` there (the stores' own credentials still apply). |
| `secrets.keepOnUninstall` | `true` | Adds `helm.sh/resource-policy: keep` to the generated Secrets (API encryption key, MongoDB, Neo4j, Qdrant and Redis credentials), so an uninstall leaves them with the retained volumes and a reinstall of the same release name reuses them (the Neo4j volume keeps the password it first started with). Set `false` to delete them with the release. |
| `qdrant.external.host`, `.port`, `.https` | empty, `6334`, `false` | Existing Qdrant (gRPC). An API key goes in `api.secrets.qdrantApiKey` (or `Modules__qdrant__ApiKey` in `api.secrets.existingSecret`) and needs `https: true`. |
| `neo4j.external.uri`, `.user` | empty, `neo4j` | Existing Neo4j. The password comes from `api.secrets.neo4jPassword` or from `api.secrets.existingSecret` (key `Modules__neo4j__Password`). |
| `api.config.mcp.allowedHosts` | `[]` | `Lari__Runtime__Mcp__AllowedHosts` (comma-joined): the hosts a remote MCP server URL may use (an entry also allows its subdomains). Empty: no remote MCP server can be saved or called. |
| `api.config.mcp.oauth.enabled` | `false` | `Lari__Runtime__Mcp__OAuth__Enabled`: lets a tenant administrator connect a remote MCP server through a browser sign-in (OAuth). Needs `api.config.mcp.allowedHosts`, `allowedAuthorizationServerHosts` and `publicBaseUrl`; the chart refuses to render without them. |
| `api.config.billing.analytics.rollupsEnabled`, `.graceMinutes`, `.retentionRawDays` | `false`, `60`, `0` | `Billing__Analytics__Rollups__Enabled`, `Billing__Analytics__Rollups__GraceMinutes` (0 to 1440: how long after midnight UTC a day stays open; the export uses it too) and `Billing__Analytics__Retention__RawDays` (`0` keeps every raw row; above `0` it needs `rollupsEnabled` and the ledger and generation datasets of `api.config.billing.export`, and at least 31; the render fails otherwise). See [usage analytics and retention](../../docs/core/billing-and-pricing.md) and the [Parquet export](../../docs/operations/usage-export.md). |
| `api.config.mcp.oauth.allowedAuthorizationServerHosts` | `[]` | `Lari__Runtime__Mcp__OAuth__AllowedAuthorizationServerHosts` (comma-joined): hosts the authorization server endpoints may use (an entry also allows its subdomains). Empty: every flow is refused. |
| `api.config.mcp.oauth.publicBaseUrl` | `""` | `Lari__Runtime__Mcp__OAuth__PublicBaseUrl`: the https address of the web console (http only for localhost or a loopback address); the callback is `{publicBaseUrl}/oauth/mcp/callback`. |
| `api.config.mcp.oauth.allowDynamicRegistration` | `false` | `Lari__Runtime__Mcp__OAuth__AllowDynamicRegistration`: whether a dynamic client registration request (RFC 7591) may be sent. |
| `api.config.mcp.oauth.attemptLifetimeMinutes` | `10` | `Lari__Runtime__Mcp__OAuth__AttemptLifetimeMinutes` (1 to 30): validity of a sign-in attempt. |
| `api.config.mcp.oauth.refreshSkewSeconds` | `60` | `Lari__Runtime__Mcp__OAuth__RefreshSkewSeconds` (0 to 600): how early before expiry a token is refreshed. |
| `api.config.rag.embeddingDimensions`, `.defaultEmbeddingModule`, `.entityExtractionEnabled` | `1536`, `openrouter`, `true` | `Rag__EmbeddingDimensions`, `Rag__DefaultEmbeddingModule`, `Rag__EntityExtraction__Enabled`. The size must equal the embedding model's output. `entityExtractionEnabled: false` makes no extraction call. |
| `api.config.memoryGraph.enabled`, `.extractionChatClient`, `.minConfidence`, `.verificationMode` | `false`, `""`, `0.6`, `Relations` | `Memory__Graph__Enabled`, `Memory__Graph__Extraction__ChatClient`, `__Extraction__MinConfidence`, `Memory__Graph__Verification__Mode` (`Off`, `Relations`, `All`). Off by default: no extraction call and no job. On, each memory saved afterwards costs one chat call (plus one for the relation check) billed under `memory_graph_extraction` and `memory_graph_verification`; an empty chat client uses the default chat provider of the tenant. `.extractionModel`, `.verificationChatClient` and `.verificationModel` (`Memory__Graph__Extraction__Model`, `Memory__Graph__Verification__ChatClient`, `Memory__Graph__Verification__Model`) choose the model of the extraction and the provider and model of the relation check (empty: the provider default model, and the extraction provider and model). All of these are host defaults: a tenant can choose its own provider and model in its memory policy, and a tenant policy can switch the extraction off but never on when `enabled` is false. See [the memory guide](../../docs/core/budgets-memory-identity.md). |
| `api.config.memoryGraph.recallEnabled`, `.recallMaxAdded`, `.failedJobRetentionDays` | `false`, `2`, `7` | `Memory__Graph__Recall__Enabled`, `Memory__Graph__Recall__MaxAdded`, `Memory__Graph__Retention__FailedJobDays` (1 to 365). `recallEnabled: true` lets the recall boost and add memories found through the graph; false keeps the recall unchanged. |
| `api.config.status.probes.prometheusUrl` | `""` | `System__Status__Probes__PrometheusUrl`: the Prometheus the API probes (`/-/ready`) for the Dependencies table of the System status screen. Empty uses the bundled Prometheus when `observability.stack.prometheus` is enabled, otherwise there is no Prometheus row. The bundled Prometheus NetworkPolicy admits the API pods on 9090 for this. The Last backup card reads Not monitored unless `mongodb.backup.apiStatus.enabled` mounts the backup claim into the API. |
| `api.config.rag.hydeEnabled` | `false` | `Rag__HyDE__Enabled`: host switch for HyDE query expansion. Each search on a collection with HyDE on then makes one chat call. |
| `api.config.rag.entityExtractionBatchSize`, `.entityExtractionMaxEntitiesPerChunk`, `.entityExtractionMinChunkCharacters`, `.entityExtractionMinMentions`, `.entityExtractionProfile` | `4`, `8`, `80`, `2`, `legacy` | `Rag__EntityExtraction__BatchSize`, `__MaxEntitiesPerChunk`, `__MinChunkCharacters`, `__MinMentions`, `__Profile` (`legacy` or `grounded`; `grounded` drops entities whose name is not in their chunk): chunks per extraction call (about one extra chat call per four chunks that carry prose), entities kept per chunk, characters of prose a chunk needs to be sent, and chunks of a document that must mention a technology or concept before it is kept. See [RAG](../../docs/rag/index.md#entity-extraction-for-the-document-graph). |
| `modules.seedDefaults` | `true` | `Lari__Modules__SeedDefaults`: enable the default set for the first tenant at start. |
| `modules.defaultEnabled` | `[]` | `Lari__Modules__DefaultEnabled`: replaces the built-in set (see the [API README](../../Lari/Lari.AI.Api/README.md#default-modules)); empty keeps it. |
| `modules.<id>.enabled` | unset | `Modules__<id>__Enabled`: `true` or `false` for one module, winning over the set. |
| `modules.<id>.parameters.<Name>` | unset | `Modules__<id>__<Name>`: a non-secret module parameter, pinned against tenant overrides. A name that looks like a credential fails rendering: one containing `apikey`, `api_key`, `accesskey`, `privatekey`, `secret`, `password`, `passwd`, `credential` or `connectionstring`, or ending in `key` or `token` (case-insensitive). `MaxOutputTokens` and `ThinkingBudgetTokens` end in `Tokens` and pass. |

Ready-made values are in `values-examples/`: `defaults.yaml` (everything bundled, including MongoDB), `chat-provider-only.yaml` (no RAG stores, only the provider modules you name), `external-stores.yaml` (external Qdrant and Neo4j, one module turned off), `external-mongodb.yaml` (API state on a MongoDB you operate), `postgres-persistence.yaml` (PostgreSQL provider) and `memory-persistence.yaml` (no database, state lost on restart). `k3d-verification.yaml` is the profile of the multi-node cluster run (automatic default agent, Google Gemini embeddings at 1536 dimensions, the offline `local-echo` provider, a run rate limit of 600 per minute, NetworkPolicies on): layer it over `defaults.yaml` with `scripts/verify-l4ri-cluster.sh install` (see [Helm cluster verification](../../docs/operations/helm-cluster-verification.md); the Docker host needs 12GB). `scripts/validate-l4ri-app.sh` lints and renders each of them. The bundled workloads have been rendered and linted only (the cluster run above is prepared but has not been done); they have not been installed on a cluster in this repository (the MongoDB container flags were exercised with a throwaway `docker run`, not in Kubernetes).

The generic GraphStorage provider is opt-in for an external Neo4j. Set
`api.config.modules.neo4j.uri` and optionally `user`; set
`api.secrets.neo4jPassword` for the chart-managed Secret, or provide
`Modules__neo4j__Password` in `existingSecret`. The URI must not contain
username/password user-info. A configured Neo4j module is registered without
connecting during API startup and does not replace Runtime's in-memory graph
default; tenants/capabilities select the registered module explicitly.

OpenTelemetry instrumentation is registered by the host, while OTLP exporting
is disabled by default. Set `api.config.openTelemetry.enabled=true` and provide
`api.secrets.openTelemetryOtlpEndpoint`, or provide
`OpenTelemetry__Exporter__Otlp__Endpoint` in `existingSecret`. The chart
requires an endpoint for its managed Secret when exporting is enabled.

The reference API's fuller observability pipeline (redacted logs, correlation id,
`Lari:Observability:*`) is off by default. Set `api.config.observability.enabled=true`
to turn it on; `serviceName` and `metricsMode` (`scrape` or `otlp`) are optional and the
OTLP endpoint stays the Secret value above. `api.config.observability.scrape.enabled`
adds the opt-in, **anonymous** metrics endpoint (`scrape.path`, default `/metrics`):
never route it through the public ingress. When `scrape.port` is set, the API also
listens on it, the pod and the Service get a port named `metrics`, and the endpoint
answers 404 on every other port. The reference image serves the Prometheus
text format there (the exporter is part of the API host only); see the [observability guide](../../docs/observability/index.md#scrape-endpoint-of-the-reference-api).

## Observability

Telemetry has two parts, both off by default: the API's own telemetry (`api.config.observability.*`) and an optional bundled backend stack for test clusters (`observability.*`). Guide, dashboards and the compose equivalent: [docs/observability/index.md](../../docs/observability/index.md#turn-telemetry-on-for-a-test-stack).

~~~sh
helm upgrade --install lari ./helm/l4ri-app -f helm/l4ri-app/values-examples/defaults.yaml \
  -f helm/l4ri-app/values-examples/observability.yaml --set-string api.image.tag=... --set-string web.image.tag=...
kubectl port-forward svc/lari-grafana 3000:3000
kubectl get secret lari-grafana-auth -o jsonpath='{.data.admin-password}' | base64 -d   # user: admin
~~~

**API telemetry** (renders only with `api.config.observability.enabled=true`; redaction stays on and has no switch):

| Key | Default | Environment variable and meaning |
| --- | --- | --- |
| `serviceName` | `lari-api` | `Lari__Observability__ServiceName`: `service.name` and the Loki `service_name` label. The shipped dashboards query `lari-api`. |
| `environment` | `""` | `Lari__Observability__Environment` (Loki label `deployment_environment`). |
| `logLevel` | `""` | `Logging__LogLevel__Default`: Trace, Debug, Information, Warning, Error or Critical; empty keeps Information. |
| `metricsMode` | `""` | `Lari__Observability__Metrics__Mode`: `scrape` or `otlp`. |
| `scrape.enabled`, `.path`, `.port`, `.annotations` | `false`, `/metrics`, `""`, `false` | The anonymous Prometheus endpoint. With the bundled Prometheus or a ServiceMonitor and no port the chart uses 9464 (a dedicated container and Service port named `metrics`). `annotations` adds `prometheus.io/scrape`, `/port` and `/path` to the API pods. |
| `traces.samplingRatio` | `""` | `Lari__Observability__Traces__SamplingRatio`, 0 to 1, head sampling; empty keeps 1. With the tail-sampling collector (`observability.stack.collector.enabled`) the chart renders `"1"` and any other value is refused: the collector decides. |
| `captureContent` | `false` | `Lari__Observability__CaptureContent`: true adds the prompt and the response, truncated and redacted, to the model-call spans. Off: spans and the `lari.model.*` metrics carry provider, model, tokens, cost and timing only. |
| `otlp.protocol` | `""` | `Lari__Observability__Otlp__Protocol`: `grpc` or `http/protobuf`. |
| `otlp.endpoint`, `.tracesEndpoint`, `.logsEndpoint`, `.metricsEndpoint` | `""` | `Lari__Observability__Otlp__*Endpoint`. A shared endpoint also moves logs to OTLP; to send only traces set `tracesEndpoint`. With the bundled Tempo and no explicit traces endpoint it points at the Tempo. |
| `otlp.endpointSecretRef`, `otlp.headersSecretRef` | empty | `name` and `key` of a Secret: the shared endpoint (`Lari__Observability__Otlp__Endpoint`) or `OTEL_EXPORTER_OTLP_HEADERS`, injected with `secretKeyRef`, never into a ConfigMap. The headers are read by the OpenTelemetry SDK exporters (traces, metrics) and by the Serilog OTLP log sink; the sink prefers `OTEL_EXPORTER_OTLP_LOGS_HEADERS` (through `api.extraEnv`) when it is set. |
| `userHashKeySecretRef` | empty | `name` and `key` of a Secret that holds the key of the user hash (at least 32 characters, `Lari__Observability__UserHashKey`), injected with `secretKeyRef`. With it every run log line carries `user_hash`, a 16 character keyed hash of the user; without it the field is left out and the API logs one Warning at start. |
| `loki.url`, `.labels`, `.tenantId` | `""`, `[]`, `""` | `Logging__Loki__Url` (the bundled Loki when empty), `Logging__Loki__Labels` (at most 8; names that look like tenant, user, run, trace, span, session or request ids are refused), `Logging__Loki__TenantId`. |

**Rate limits** (`api.config.rateLimiting.*`, always rendered): `enabled` (`true`, `Lari__RateLimiting__Enabled`), `store` (`process`, `Lari__RateLimiting__Store`; `redis` keeps the windows in the release's Redis so a limit holds across replicas, at the price of one Redis round trip per limited request, and needs Redis; with `process` and several replicas every replica admits the full limit, so a limit of 30 admits up to 30 times the replicas; when Redis does not answer within 50 ms the pod judges the request itself and counts `lari.ratelimit.fallback`), `runs.permitPerMinute` (`30`, run starts per tenant and user per minute) and `auth.permitPerMinute` (`10`, authentication requests per client address per minute). A value outside 1 to 1000000 stops the API at start. Raise `runs.permitPerMinute` for a load run from few users; `enabled=false` turns every limit off, for an API behind a gateway that limits in front of it. The keys are plain ConfigMap entries next to the observability ones.

A render fails for a ratio outside 0 to 1, an unknown protocol or log level, a URL with credentials, an unsafe label, a Secret reference without its key, or a ServiceMonitor without `scrape.enabled`.

**Bundled backends** (`observability.stack.enabled=true`; test clusters only): single-replica Deployments with `Recreate` strategy, non-root users, read-only root filesystems, dropped capabilities, resource requests and limits, a small PVC (or an `emptyDir`) each, and an ingress NetworkPolicy (`networkPolicy.enabled`, like the data stores).

| Component | Image (checked against the registry) | Notes |
| --- | --- | --- |
| Loki (`stack.loki`) | `grafana/loki:3.6.11` | Single binary, filesystem storage, 7 days of retention, single tenant. Accepts traffic from the API and Grafana pods. |
| Prometheus (`stack.prometheus`) | `prom/prometheus:v3.15.1` | Scrapes every API pod through the headless Service `<api>-metrics` (labelled with the environment: `api.config.observability.environment`, else `api.environment`) and itself. Scrapes every `scrapeInterval` (default `15s`). Keeps 15 days (`retention`); runs with exemplar storage; always loads the ConfigMap `<prometheus>-rules`, mounted at `/etc/prometheus-rules` (the recording rules of the Rightsizing dashboard, and with `observability.alerts.enabled` the alert rules). `kubeletScrape.enabled` also scrapes the kubelet cAdvisor endpoint through the API server proxy for the Infrastructure dashboard and creates a ServiceAccount and ClusterRole (nodes, nodes/proxy, nodes/metrics). It also scrapes the kubelet volume statistics (job `kubelet`, only `kubelet_volume_stats_capacity_bytes`, `_available_bytes` and `_used_bytes` are kept) for the volume panel and the LariVolumeNearlyFull alert. `observability.stack.kubeStateMetrics.enabled` (off by default) adds kube-state-metrics (pods, nodes and HorizontalPodAutoscalers; a Deployment, a ServiceAccount and a ClusterRole with list and watch, a headless Service and an ingress policy for the Prometheus) and the Prometheus job `kube-state-metrics`; the Rightsizing requests and the LariContainerRestarting alert need it. Panels that need these opt-in sources (generated always, a no-data text names the switch while the source is off): `kubeletScrape.enabled` for the Infrastructure volume panels and the alert `LariVolumeNearlyFull`; `kubeStateMetrics.enabled` for the Infrastructure pod readiness panel, the Rightsizing request, node allocatable and autoscaler panels and the alert `LariContainerRestarting`. The API metrics port accepts traffic from Prometheus only. |
| Grafana (`stack.grafana`) | `grafana/grafana:12.4.16` | ClusterIP Service, reachable with `kubectl port-forward`; ingress only from pods of the namespace. Admin user and a generated password in the Secret `<release>-grafana-auth` (kept on uninstall; `auth.existingSecret` to bring your own). Datasources Loki and Prometheus (and Tempo) and eight generated dashboards are provisioned (a dashboard that is no longer in the package, or one created by hand in the folder Lari, is deleted: `disableDeletion: false`), one ConfigMap per dashboard (`<release>-grafana-dash-<uid>`, one projected volume); the home dashboard is the Environment overview. |
| Tempo (`stack.tempo`, default off) | `grafana/tempo:2.9.0` | OTLP gRPC 4317 and HTTP 4318, local storage, 7 days. |
| OpenTelemetry Collector (`stack.collector`, default off) | `otel/opentelemetry-collector-contrib:0.165.0` | Tail sampling in front of Tempo; needs `stack.enabled` and `stack.tempo.enabled`. See below. |

**Datastore metrics.** The bundled Prometheus scrapes the native `/metrics` of the bundled Qdrant (`observability.stack.prometheus.qdrantScrape.enabled`, default `true`; it needs the bundled Qdrant). Qdrant answers only with its API key, so Prometheus reads it from a file that is one item (`qdrant.auth.apiKeyKey`) of the existing `<release>-qdrant-auth` Secret, mounted read-only into the Prometheus pod; no template reads or prints the value, and the Qdrant NetworkPolicy admits Prometheus on 6333 only while the scrape is on. `observability.exporters.mongodb.enabled` (default `false`; needs `stack.prometheus` and the bundled MongoDB, otherwise the render fails) adds the Percona `mongodb_exporter` (`exporters.mongodb.image`, a pinned tag, default `0.43.1`, not checked against the registry here: run `docker manifest inspect` first), one pod with the hardened container context, the key `monitor-password` in the MongoDB Secret (`mongodb.auth.monitorPasswordKey`) and the user `lari_monitor` with the role `clusterMonitor`, which the `mongodb-init` container creates only when that key exists. The exporter connects over TLS with the CA certificate only and the password is an environment variable from the Secret. The Npgsql meter is registered by the API (PostgreSQL pool panel). Checked by `scripts/tests/helm-datastore-scrape.test.mjs` and the render cases of `scripts/validate-l4ri-app.sh`; not rendered with Helm or run on a cluster here.

**Tail-sampling collector** (`observability.stack.collector.enabled=true`, off by default). With the collector off the API keeps head sampling (`traces.samplingRatio`) and sends traces straight to Tempo, exactly as before. With it on, the chart renders `templates/obs-collector.yaml` (a ConfigMap built from `files/observability/otel-collector.yaml`, a Service on OTLP 4317 and 4318, and one Deployment replica with the `Recreate` strategy: tail sampling needs every span of a trace in one process), an ingress NetworkPolicy that admits the API pods on 4317 and 4318, and an extra rule on the Tempo policy that admits the collector. The API then samples every trace (`Lari__Observability__Traces__SamplingRatio: "1"`) and sends them to `http://<release>-collector:4317`; the collector holds each trace for `decisionWaitSeconds` and keeps it when it has an error span (policy `errors`), when it is at least `slowThresholdMs` long (`slow`), or when the probabilistic policy picks it (`sample`, `keepRatio` of the rest); it exports what it keeps to the bundled Tempo. The API never depends on the collector: the exporter failure policy of the OpenTelemetry SDK is unchanged, so a collector that is down loses traces, not requests. A pod restart loses the traces still being decided.

| Key | Default | Meaning |
| --- | --- | --- |
| `stack.collector.enabled` | `false` | Render the collector. Refused unless `stack.enabled` and `stack.tempo.enabled` are true (its only exporter target is the bundled Tempo), and unless `api.config.observability.traces.samplingRatio` is empty or 1 and `api.config.observability.otlp.tracesEndpoint` is empty (the traces would bypass the collector). A shared `otlp.endpoint` keeps serving logs and metrics; traces go to the collector. |
| `stack.collector.image.repository`, `.tag`, `.pullPolicy` | `otel/opentelemetry-collector-contrib`, `0.165.0`, `IfNotPresent` | The tag must be a pinned version (an empty tag and `latest` are refused). 0.165.0 was checked against the Docker Hub registry and its contrib manifest lists the `tail_sampling` processor. |
| `stack.collector.decisionWaitSeconds` | `10` | How long a trace is held before the decision (1 to 120). |
| `stack.collector.maxTraces` | `50000` | Traces held in memory (1000 to 1000000). Size the memory limit for it: see [the guide](../../docs/observability/index.md#tail-sampling-collector). |
| `stack.collector.slowThresholdMs` | `30000` | A trace at least this long is always kept. |
| `stack.collector.keepRatio` | `0.1` | Fraction of the other traces that is kept (0 to 1). |
| `stack.collector.resources` | 50m / 192Mi requests, 500m / 768Mi limits | Not measured (the collector is off by default). |

The collector is checked offline only (`scripts/validate-l4ri-app.sh` renders it and refuses each invalid value; `scripts/tests/helm-collector.test.mjs` checks the sources without Helm). The sampling behaviour (every error trace kept, about `keepRatio` of the others) is a runtime property of the collector that these checks do not cover; observe it on a cluster.

`observability.serviceMonitor.enabled` renders a `ServiceMonitor` for the API metrics port (`interval` default `30s`, `scrapeTimeout` default `10s`), only when the `monitoring.coreos.com/v1` API exists or `forceRender` is true. The chart renders and validates offline (`scripts/validate-l4ri-app.sh`); the configuration files and dashboards are shared with the Compose overlay. For a run of the bundled stack on a cluster see [Helm cluster verification](../../docs/operations/helm-cluster-verification.md).

**Resources.** Every container of the chart, init containers included, has explicit requests and limits (`api`, `web`, `mongodb`, `redis`, `qdrant`, `neo4j`, the stack components). The defaults come from measurements of the running community stack (one tenant, light data) and are generous: memory requests about 1.3 to 1.5 times the p95, limits about twice the maximum (Qdrant and Neo4j at least 2Gi), CPU requests 2 to 3 times the p95. The requests of the whole stack with observability add up to 1950m and 4352Mi for one API replica and 2200m and 5216Mi for two (the replicated example). The table, the totals, the caveat (Qdrant, Neo4j, API and Prometheus grow with data, concurrency, series and retention) and how to re-measure with `scripts/observability/monitor-resources.sh` and `summarize-resources.mjs` are in [Resource sizing](../../docs/operations/resource-sizing.md). `values-examples/small.yaml` is a smaller profile for single-node clusters. The Compose files set no limits.

## Persistence (bundled MongoDB)

The store of the community API is chosen with `api.config.persistence.provider` (`mongodb` by default, `postgresql` or `memory`; see [Persistence providers](../../docs/persistence/providers.md)). **A plain `helm install` is persistent**: with the default provider the chart deploys its own MongoDB, like the Compose install, and wires the API to it. Nothing falls back to in-memory state silently: `provider=mongodb` without a bundled or external MongoDB, and `postgresql` without `ConnectionStrings__Postgres` fail the render with a message naming the missing setting (`memory` is chosen explicitly, see `values-examples/memory-persistence.yaml`).

The bundled MongoDB (`mongodb.enabled`, default `true`) is one StatefulSet pod:

- image `mongo:8.0.32` (the tag Compose and the integration suites pin), started with `--auth --bind_ip_all --tlsMode requireTLS ... --wiredTigerCacheSizeGB <mongodb.wiredTigerCacheSizeGB>` (default `0.5`); the image entrypoint creates the root user on the first start of an empty volume;
- the same hardening as the Compose service: user and group `999`, `runAsNonRoot`, all capabilities dropped, no privilege escalation, read-only root filesystem with `emptyDir` mounts for `/tmp` and `/data/configdb`, `RuntimeDefault` seccomp. Kubernetes cannot set ulimits (Compose raises `nofile` to 64000); container runtimes normally start containers with a high limit;
- data on a PVC (`mongodb.persistence.size`, default `5Gi`, `storageClassName`); `persistence.enabled=false` uses an `emptyDir` and loses the data with the pod;
- a headless Service `<release>-mongodb` on port `27017`; authenticated exec readiness, liveness and startup probes (`mongosh` ping with the root password from the container environment); a NetworkPolicy that admits port `27017` only from this release's API pods (`networkPolicy.enabled`);
- the credentials in `<release>-mongodb-auth` (generated, kept across upgrades with `lookup` and `helm.sh/resource-policy: keep` via `secrets.keepOnUninstall`): the root password (`password`, used only by the MongoDB pod and the `mongodb-init` init container), the application user's (`app-password`) and the backup user's (`backup-password`). The Secret also holds `connection-string`, `mongodb://lari_app:<percent-encoded app password>@<release>-mongodb:27017/<database>?authSource=<database>&appName=lari-api&tls=true`; the API container reads it as `ConnectionStrings__Mongo` through `secretKeyRef`, so no password is in a ConfigMap or a pod spec, and the API never receives the root password. A Secret from an earlier chart version gains the two new keys on `helm upgrade` (the root password is kept).
- an init container `mongodb-init` in the API pods (same image, user 999, read-only root) that, after MongoDB accepts connections, runs `files/mongodb-init-users.js` as root: it creates or updates (rotating the password) the application user `lari_app` (roles `readWrite` and `dbAdmin` on the application database only) and the backup user `lari_backup` (roles `backup` and `restore`). It runs on every API pod start and is idempotent, so it works on a fresh volume and on one that already holds data (the image's `docker-entrypoint-initdb.d` scripts run only on an empty volume). The script is the same file as `Lari/Lari.AI.Api/mongo/init-users.js` (the validation script checks that they are identical);
- TLS (`mongodb.tls.enabled`, default `true`): `<release>-mongodb-tls` holds a CA and a server certificate created with Helm's `genCA` and `genSignedCert` (no cert-manager; SANs: the service, its namespaced and `.svc` names, the pod name and `localhost`; server certificate 730 days, CA 1825), kept across upgrades with `lookup` like the other generated Secrets. `mongod` mounts it read-only (`server.pem`, certificate then key); the API, the init container and the backup job mount only the CA certificate (`ca.crt`, never the key) and the API trusts exactly that CA through `Lari__Persistence__Mongo__TlsCaFile`. Pods restart when the Secret changes (checksum annotations). Opt out with `mongodb.tls.enabled=false` (plaintext inside the cluster; the NetworkPolicy still limits who can connect) or bring your own with `mongodb.tls.existingSecret` (keys `ca.crt` and `server.pem`, a certificate that names `<release>-mongodb` and `localhost`); The database name is `api.config.persistence.mongo.database` (default `lari`). The data volume keeps the root password it was first initialised with, so deleting the Secret but keeping the PVC locks you out: keep both together;
- `Lari__Persistence__Mongo__Required=true` by default (`api.config.persistence.mongo.required`; it is `false` in the rendered ConfigMap for any other provider);
- an init container `wait-for-mongo` in the API pods (`busybox` `nc -z` on the service port, bounded by `mongodb.waitTimeoutSeconds`, default 300) because the host fails its start when MongoDB is unreachable and Helm has no `depends_on`. After the timeout the init container fails and Kubernetes restarts it.

| Value | Default | Effect |
| --- | --- | --- |
| `mongodb.enabled` | `true` | Deploy MongoDB. It renders only when the provider is `mongodb`, no connection string is supplied and (see below) no existing API Secret owns it. |
| `mongodb.image`, `mongodb.wiredTigerCacheSizeGB`, `mongodb.resources` | `mongo:8.0.32`, `0.5`, requests 1 CPU / 512Mi, limits 2 CPU / 1536Mi | Image, storage-engine cache (keep it well below the memory limit) and pod resources. |
| `mongodb.persistence.enabled`, `.size`, `.storageClassName` | `true`, `5Gi`, default class | Data volume. |
| `mongodb.auth.existingSecret`, `.passwordKey`, `.appPasswordKey`, `.backupPasswordKey`, `.connectionStringKey`, `.password`, `.appPassword` | empty, `password`, `app-password`, `backup-password`, `connection-string`, empty, empty | Existing Secret that you manage (GitOps, `helm template`): it must hold the four keys (root, application and backup passwords, and the connection string of the application user with a percent-encoded password). `password` and `appPassword` are optional fixed passwords instead of generated ones (not with `existingSecret`; any characters, the chart encodes them in the URI). |
| `mongodb.tls.enabled`, `.existingSecret`, `.caKey`, `.serverPemKey`, `.validityDays`, `.caValidityDays` | `true`, empty, `ca.crt`, `server.pem`, `730`, `1825` | TLS on the bundled MongoDB, see above. |
| `mongodb.backup.enabled`, `.schedule`, `.keep`, `.persistence.*`, `.resources` | `false`, `17 3 * * *`, `7`, new 5Gi PVC kept on uninstall, small | Scheduled `mongodump` CronJob, see below. |
| `mongodb.backup.apiStatus.enabled` | `false` | Mounts `mongodb.backup.persistence.existingClaim` read-only into the API, so the System status screen shows the newest dump. The claim must be `ReadWriteMany`. |
| `mongodb.init.resources` | small | Resources of the `mongodb-init` container. |
| `mongodb.external.uri` | empty | Existing MongoDB: full connection string, written only to the API Secret as `ConnectionStrings__Mongo` and disabling the bundled MongoDB. Same as `api.secrets.mongoConnectionString`, which wins when both are set. |
| `mongodb.waitImage`, `mongodb.waitTimeoutSeconds` | `busybox:1.37.0`, `300` | The wait init container. |

External MongoDB: set `mongodb.enabled=false` and `mongodb.external.uri` (or `api.secrets.mongoConnectionString`, or `ConnectionStrings__Mongo` in `api.secrets.existingSecret`); credentials and TLS options belong in that string (see `values-examples/external-mongodb.yaml`). `mongodb.enabled=false` without any of them fails the render. An `api.secrets.existingSecret` owns `ConnectionStrings__Mongo` and therefore disables the bundled MongoDB (the API's `env` entry would otherwise override it), unless `mongodb.auth.existingSecret` is also set: that combination (both Secrets managed by you) deploys the bundled MongoDB and the API reads its connection string from your MongoDB Secret. Another provider (`postgresql`, `memory`) never renders the bundled MongoDB. The `l4ri-infra` chart (`l4ri-mongodb`, unauthenticated, local profile only) remains a way to share one MongoDB between releases.

With MongoDB the API keeps users, tenants, module configuration, secrets, agents, chat sessions, run history and the other core state across restarts (the list is in the [Api README](../../Lari/Lari.AI.Api/README.md#persistence)). MongoDB must be reachable while the API starts (it creates its indexes first) and `/health/ready` fails while it is not. Vector storage and locally uploaded files stay in Qdrant and on the API volume, so a single API replica remains the supported shape. The bundled MongoDB is a single node without replication or backups: back up the volume (or use a managed MongoDB through `mongodb.external.uri`) for production data.

Redis is **locks and cache** by default: the chart deploys a bundled, ephemeral Redis (`redis.enabled`, one pod, emptyDir, no append-only file, password in a generated Secret, `maxmemory` 64 MB with `noeviction`, ingress only from the API pods) and wires the API to it (`ConnectionStrings__Redis` from a Secret reference) unless `api.secrets.redisConnectionString` or `api.secrets.existingSecret` supplies a Redis; with `api.secrets.existingSecret`, setting `redis.auth.existingSecret` too keeps the bundled Redis. Its Deployment uses `Recreate`, so two empty instances never grant the same lock. It holds nothing that must survive a restart, and Redis is never a persistence provider. Redis is optional. Set `api.secrets.redisConnectionString` or the same key in `api.secrets.existingSecret`; `api.config.persistence.redis.required=true` makes Helm and the host require it. The API then shows one non-core Redis (locks and cache) module on the Modules page, whatever the persistence provider.

### MongoDB TLS

The bundled MongoDB requires TLS by default (`mongodb.tls.enabled=true`). Helm creates the CA and the server certificate on the first install and stores them in `<release>-mongodb-tls` (`ca.crt`, and `server.pem` with the certificate and the private key). The Secret is looked up and reused on every upgrade, so the certificates do not change with a release, and it is kept on uninstall (`secrets.keepOnUninstall`). Under `helm template`, or when `lookup` cannot read the cluster, a new pair is rendered every time: for GitOps use `mongodb.tls.existingSecret`.

- **Renewal.** The server certificate is valid 730 days (`mongodb.tls.validityDays`) and the CA 1825 (`caValidityDays`); nothing renews them automatically and the chart does not keep the CA key, so a renewal issues a new CA and certificate: `kubectl delete secret <release>-mongodb-tls`, then `helm upgrade` with the same values. The Secret is created again and the MongoDB StatefulSet and the API Deployment roll (their `checksum/mongodb-tls` annotation changes). Check the expiry with `kubectl get secret <release>-mongodb-tls -o jsonpath='{.data.server\.pem}' | base64 -d | openssl x509 -noout -enddate`.
- **Your own certificate.** `mongodb.tls.existingSecret=<name>` with `ca.crt` and `server.pem` (certificate chain, then key) whose certificate names `<release>-mongodb` and `localhost`. cert-manager can produce such a Secret; the chart does not require it.
- **Opt out.** `mongodb.tls.enabled=false` drops `--tlsMode`, the CA mount and `tls=true` from the connection string. Only for a throwaway cluster: the traffic is plaintext inside the cluster (the NetworkPolicy still limits who can connect).
- **External MongoDB.** Put `tls=true` in the connection string; a public certificate is trusted through the system store. A private CA for an external server is configured with `api.extraEnv` (`Lari__Persistence__Mongo__TlsCaFile` pointing at a mounted file, with `api.extraVolumes` and `api.extraVolumeMounts`).

### MongoDB backup and restore

`mongodb.backup.enabled=true` (default `false`; example `values-examples/mongodb-backup.yaml`) adds a CronJob `<release>-mongodb-backup` that runs `mongodump --archive --gzip` as `lari_backup` over TLS at `mongodb.backup.schedule` (default `17 3 * * *`) and writes `lari-<UTC timestamp>.archive.gz` (mode 600) to the PVC `<release>-mongodb-backup` (`mongodb.backup.persistence.*`, kept on uninstall; or `existingClaim`), keeping the newest `mongodb.backup.keep` (default 7) files. The pods run as user 999 with a read-only root filesystem and all capabilities dropped; the NetworkPolicy admits them next to the API pods. The PVC is on the same cluster as the data: copy dumps out (`kubectl cp`) for protection against losing the cluster. The dump holds the secrets the API stored, encrypted with `LARI_ENCRYPTION_KEY`: keep that key with the dumps.

The System status screen reads **Not monitored** for the last backup unless `mongodb.backup.apiStatus.enabled=true`. That mounts the backup claim read-only at `/var/lib/lari/backups` in the API, which lists the dump file names and nothing else. The CronJob pod and the API pod can run on different nodes, so the option needs `mongodb.backup.persistence.existingClaim` pointing to a `ReadWriteMany` claim that you create; the chart refuses to render it with the `ReadWriteOnce` claim it creates itself. The directory of that volume must be listable by the API user.

To take a dump now: `kubectl create job --from=cronjob/<release>-mongodb-backup manual-backup-1`.

To restore, scale the API to zero, run a throwaway pod that mounts the backup PVC and the CA, and run `mongorestore`; the pod below uses the same image, the backup password from the Secret and the standard flags (replace the file name and release name; `--drop` replaces the collections of the application database, leave it out and add `--nsFrom 'lari.*' --nsTo 'lari_check.*'` to restore beside the live data):

```bash
kubectl scale deployment/<release>-api --replicas=0
kubectl run mongo-restore --rm -it --restart=Never --image=mongo:8.0.32 --overrides='{
  "spec": {"securityContext": {"runAsUser": 999, "runAsGroup": 999, "fsGroup": 999},
    "containers": [{"name": "mongo-restore", "image": "mongo:8.0.32", "stdin": true, "tty": true,
      "command": ["/bin/sh", "-c", "printf \"password: %s\\n\" \"$MONGO_BACKUP_PASSWORD\" > /tmp/m.yml; mongorestore --config /tmp/m.yml --host <release>-mongodb --ssl --sslCAFile /etc/lari/mongo-tls/ca.crt --username lari_backup --authenticationDatabase admin --archive=/backups/lari-<timestamp>.archive.gz --gzip --drop --nsInclude \"lari.*\""],
      "env": [{"name": "HOME", "value": "/tmp"}, {"name": "MONGO_BACKUP_PASSWORD", "valueFrom": {"secretKeyRef": {"name": "<release>-mongodb-auth", "key": "backup-password"}}}],
      "volumeMounts": [{"name": "backups", "mountPath": "/backups"}, {"name": "ca", "mountPath": "/etc/lari/mongo-tls"}, {"name": "tmp", "mountPath": "/tmp"}]}],
    "volumes": [{"name": "backups", "persistentVolumeClaim": {"claimName": "<release>-mongodb-backup"}},
      {"name": "ca", "secret": {"secretName": "<release>-mongodb-tls", "items": [{"key": "ca.crt", "path": "ca.crt"}]}},
      {"name": "tmp", "emptyDir": {}}]}}'
kubectl scale deployment/<release>-api --replicas=1
```

The procedure uses the same `mongorestore` flags as the Compose scripts (`scripts/restore-mongo.sh`). See the [runbook](../../docs/operations/mongodb-backup-restore.md).

## Credentials, hosts and the web runtime

Optional OpenRouter credentials use `api.secrets.openrouterApiKey` and are
rendered only into the Secret, never the ConfigMap. When any API Secret data
changes (whether the chart manages it or another release does), increment
`api.secrets.rolloutNonce`; when literal extension env values change, increment
`api.extensionRolloutNonce`. Pod annotations contain hashes
of Secret/reference names and non-secret nonces, never hashes of credential or
literal extension values.

`api.config.allowedHosts` configures ASP.NET Core host filtering. Its default
`"*"` matches the application default for local development; set the API's
public DNS names in deployed values. This is a generic API setting and belongs
to the community chart base.

`web.config.apiUrl` is loaded in the browser before the frontend bundle. It must
be reachable from the user's browser, not merely from a pod. The chart mounts
this value as `/tmp/lari-runtime/config.js` and sets
`LARI_RUNTIME_CONFIG_MODE=configMap`; the image entrypoint leaves the read-only
mount intact. A ConfigMap checksum restarts the web pod when the URL changes.
Compose and direct image runs use the default environment mode and `LARI_API_URL`.

## Values reference

Every key below is defined in [`values.yaml`](values.yaml). `api.*` keys apply only when
`api.enabled` is true, `web.*` keys only when `web.enabled` is true; set `api.enabled=false` for
a web-only release or `web.enabled=false` for an API-only release.

### Release-wide

| Key | Default | Effect |
| --- | --- | --- |
| `nameOverride` | `""` | Replaces the chart name in the `app.kubernetes.io/name` label and selectors. |
| `replicaCount` | `1` | Replica count for both Deployments when their autoscaling is disabled. |
| `imagePullSecrets` | `[]` | Pull secrets for both Deployments. |

### API (`api.*`)

| Key | Default | Effect |
| --- | --- | --- |
| `enabled` | `true` | Renders the API resources. |
| `fullnameOverride` | `""` | Resource name; default `<release>-api`. |
| `image.repository`, `image.tag`, `image.pullPolicy` | `lari-api`, `""` (required), `IfNotPresent` | API image. An empty tag fails rendering. |
| `environment` | `Production` | `ASPNETCORE_ENVIRONMENT`. |
| `config.frontendBaseUrl` | `http://localhost:3000` | `Frontend__BaseUrl`: the single browser origin the API allows through CORS. |
| `config.allowedHosts` | `"*"` | `AllowedHosts` (ASP.NET Core host filtering). |
| `config.httpsRedirectionEnabled` | `false` | `Lari__Security__HttpsRedirectionEnabled`. |
| `config.storageRootPath` | `/var/lib/lari/storage` | `STORAGE_LOCAL_ROOT_PATH` and the mount path of the storage volume (the `storage-local` provider only). |
| `config.workspacePath` | `/var/lib/lari/workspace` | `Agent__WorkspaceDirectory` and the mount path of the workspace volume (shared, `ReadWriteMany`, when replicated). Absolute; must not overlap `storageRootPath`. |
| `config.accessCache.mode`, `l2TtlSeconds`, `l1TtlSeconds`, `l1MaxEntries`, `redisTimeoutMilliseconds`, `circuitOpenSeconds`, `strict` | `auto`, `30`, `5`, `10000`, `150`, `10`, `false` | `Lari__Access__Cache__*`, each rendered only when it differs from the host default: the cache of the effective access of a user. `auto` is Redis when the release has Redis and in-process otherwise; `off`, `process` and `redis` force it (`redis` fails the render without Redis). Ranges: L2 5 to 300 s, L1 0 to 30 s, L1 entries 100 to 200000, Redis timeout 20 to 2000 ms, circuit 1 to 120 s. `strict: true` turns a failed invalidation into `503 access_cache_unavailable` and removes the in-process layer. The cached values are authenticated with a key derived from `LARI_ENCRYPTION_KEY` of the API Secret (nothing extra to configure; with `api.secrets.existingSecret` that Secret must hold it, the same for every pod). See [Persistence](../../docs/persistence/index.md#access-cache-redis) and [Replicated install](../../docs/operations/replicated-install.md#the-access-cache). |
| `config.moduleStoreCache.enabled`, `ttlSeconds` | `true`, `5` | `Lari__Modules__StoreCache__Enabled` and `__TtlSeconds`, rendered only when not the default: the short in-process read cache of the module enablement and configuration stores. `ttlSeconds` (0 to 300; 0 reads the stores on every call) is the longest a change made on another pod takes to be seen. |
| `config.runs.sequenceAllocator` | `auto` | `Lari__Runs__SequenceAllocator` (rendered when not `auto`): `auto` is `redis` when the run bus is, else `local`; `local` is rejected when replicated. |
| `config.chat.quotaStore` | `auto` | `Lari__Chat__QuotaStore` (rendered when not `auto`): where the counters of the saved-message caps live. `auto` uses the atomic store of MongoDB or PostgreSQL; `local` counts per pod and is rejected when replicated; `durable` needs MongoDB or PostgreSQL. |
| `config.cliAgents.enabled`, `workspaceRoot`, `sessionsRoot` | `false`, `/var/lib/lari/cli`, `""` | `Runtime__CliAgents__*`, rendered only when enabled (see [Storage and workspace volumes](#storage-and-workspace-volumes)). |
| `config.storage.tenantPrefix`, `config.storage.basePath`, `config.storage.ignoreExistingObjects` | `auto`, empty for `local`, `aws-s3`, `azure-blob` and `gcp-gcs`, `{}` | `Modules__storage__TenantPrefix` (`auto`, `true` or `false`), `Modules__storage__<provider>__BasePath` (rendered when not empty) and `Modules__storage__<provider>__IgnoreExistingObjects`. See [Storage and workspace volumes](#storage-and-workspace-volumes). |
| `config.defaultAgent.chatClientName`, `config.defaultAgent.modelId` | `""`, `""` | `DefaultAgent__ChatClientName` and `DefaultAgent__ModelId`. Empty `chatClientName` keeps the default agent automatic (the first enabled and configured provider of `providerPreference`); a name pins it. |
| `config.defaultAgent.providerPreference`, `config.defaultAgent.localEchoEnabled` | `""`, `false` | `DefaultAgent__ProviderPreference` (comma-separated module ids; empty keeps `anthropic, google-gemini, openrouter, amazon, google, openai, zai, pollinations, local-echo`) and `Lari__Providers__LocalEcho__Enabled` (registers the offline echo provider as the last fallback). |
| `config.openTelemetry.enabled` | `false` | `OpenTelemetry__Exporter__Otlp__Enabled`; needs an OTLP endpoint Secret value. |
| `config.observability.enabled` | `false` | `Lari__Observability__Enabled`. The keys below render only when it is true. |
| `config.observability.serviceName`, `.environment`, `.logLevel`, `.metricsMode` | `lari-api`, `""`, `""`, `""` | `Lari__Observability__ServiceName`, `__Environment`, `Logging__LogLevel__Default` and `Lari__Observability__Metrics__Mode` (`scrape` or `otlp`); empty keeps the host default. The traces, OTLP and Loki keys are in [Observability](#observability). |
| `config.observability.scrape.enabled`, `.path`, `.port`, `.annotations` | `false`, `/metrics`, `""`, `false` | `Lari__Observability__Metrics__Scrape__Enabled`, `__Path` and `__Port`. A port adds `ASPNETCORE_HTTP_PORTS=8080;<port>`, a container port and a Service port named `metrics`. `scrape.enabled` needs `observability.enabled`; the port must be 1-65535 and not 8080; the path must start with `/`. The endpoint is anonymous. |
| `config.persistence.mongo.required`, `config.persistence.mongo.database` | `true`, `lari` | `Lari__Persistence__Mongo__Required` (rendered `true` only with the `mongodb` provider) and `Lari__Persistence__Mongo__Database` (letters, digits, `_` and `-`, up to 63 characters). |
| `config.persistence.redis.required` | `false` | `Lari__Persistence__Redis__Required`. |
| `config.modules.neo4j.uri`, `config.modules.neo4j.user` | `""`, `neo4j` | `Modules__neo4j__Uri` and `Modules__neo4j__User`; an explicit URI overrides the bundled and the external Neo4j (see [RAG stores](#rag-stores-and-default-modules)). |
| `config.modules.qdrant.host`, `.port`, `.https` | `""`, `6334`, `false` | `Modules__qdrant__Host`, `Port`, `Https`; an explicit host overrides the bundled and the external Qdrant. |
| `config.openrouter.model`, `baseUrl`, `siteName`, `siteUrl` | `google/gemini-3.5-flash-lite`, `https://openrouter.ai/api/v1`, `L4ri`, `http://localhost:3000` | `Modules__openrouter__*` settings. |
| `secrets.existingSecret` | `""` | Use this Secret instead of a chart-managed one; rendered with `tpl`, so the name can be templated; cannot be combined with inline credential values. |
| `secrets.name` | `""` | Name of the chart-managed Secret; default `<api name>-secrets`. |
| `secrets.rolloutNonce` | `""` | Non-secret value hashed into a pod annotation to restart the API after Secret changes. |
| `secrets.encryptionKey` | `""` | `LARI_ENCRYPTION_KEY`; when empty, generated (48 random characters) on first install and reused from the existing Secret on upgrade. |
| `secrets.allowKeyRegeneration` | `false` | An upgrade that finds no stored key and gets none is refused. `true` generates a new one: only for an installation with nothing encrypted. A client-side `helm upgrade --dry-run` cannot read the Secret and is refused too; use `--dry-run=server`. |
| `secrets.openrouterApiKey` | `""` | `Modules__openrouter__ApiKey`. |
| `config.persistence.provider` | `mongodb` | `Lari__Persistence__Provider` (`mongodb`, `postgresql`, `memory`). A provider without its connection string, or `mongodb` without a bundled or external MongoDB, fails the render; nothing falls back to memory. |
| `mongodb.*` | see [Persistence](#persistence-bundled-mongodb) | The bundled MongoDB (`enabled`, `image`, `wiredTigerCacheSizeGB`, `persistence`, `resources`, `auth`, `external.uri`, `waitImage`, `waitTimeoutSeconds`). |
| `secrets.postgresConnectionString` | `""` | `ConnectionStrings__Postgres`. |
| `redis.enabled`, `redis.image`, `redis.maxmemory`, `redis.resources`, `redis.auth.existingSecret` | `true`, `redis:8.12.0-alpine`, `64mb`, requests 50m / 96Mi and limits 500m / 192Mi, empty | The bundled ephemeral Redis for locks and cache. `auth.existingSecret` holds its password and keeps it deployed when `api.secrets.existingSecret` is set. |
| `secrets.mongoConnectionString` | `""` | `ConnectionStrings__Mongo` of an external MongoDB (same as `mongodb.external.uri`); disables the bundled MongoDB. |
| `secrets.redisConnectionString` | `""` | `ConnectionStrings__Redis`. |
| `secrets.neo4jPassword` | `""` | `Modules__neo4j__Password` for an explicit or external Neo4j; the bundled Neo4j uses its own generated Secret. |
| `secrets.qdrantApiKey` | `""` | `Modules__qdrant__ApiKey`; needs a Qdrant endpoint with `https: true`. |
| `secrets.openTelemetryOtlpEndpoint` | `""` | `OpenTelemetry__Exporter__Otlp__Endpoint`. |
| `secrets.injectAllKeys`, `secrets.allowedKeys` | `true`, `[]` | `true` injects the whole API Secret (`envFrom`). `false` injects only `LARI_ENCRYPTION_KEY` and the keys in `allowedKeys`, each as an optional `secretKeyRef`; `allowedKeys` may not list `LARI_ENCRYPTION_KEY` or a name set in `extraEnv`. |
| `service.type`, `service.port` | `ClusterIP`, `8080` | API Service. |
| `ingress.enabled`, `className`, `annotations`, `hosts`, `tls` | `false`, `""`, `{}`, `[]`, `[]` | API Ingress; `hosts` must be non-empty when enabled. |
| `storage.persistence.enabled`, `name`, `storageClassName`, `accessModes`, `size` | `true`, `""`, `""`, `[ReadWriteOnce]`, `5Gi` | PVC for the `storage-local` provider; when disabled the volume is an `emptyDir`. |
| `workspace.persistence.enabled`, `name`, `existingClaim`, `existingClaimAccessMode`, `storageClassName`, `accessModes`, `size`, `subPath`, `singleNodeCluster` | `true`, `""`, `""`, `""`, `""`, `[ReadWriteOnce]`, `5Gi`, `""`, `false` | The agent workspace volume (claim `<api name>-workspace`); `existingClaim` uses a claim that exists and creates none; when disabled the volume is an `emptyDir`. |
| `workspace.sizeLimit` | `""` | Size limit of the workspace `emptyDir` used when `workspace.persistence.enabled` is `false`. Empty renders no limit. |
| `resources` | requests 150m CPU / 512Mi, limits 2 CPU / 1Gi | API container resources. Sized from measurements of the community stack (one tenant, light data): the API stays far below the memory limit, with a CPU peak at start-up (see [Resource sizing](../../docs/operations/resource-sizing.md)). Raise the request with the number of concurrent users. |
| `securityContext`, `podSecurityContext` | Non-root, read-only root filesystem, no privilege escalation, all capabilities dropped; `fsGroup: 1654`, `RuntimeDefault` seccomp | Container and pod security contexts. |
| `probes.startup` | `path: /health/live`, no initial delay, period 5, timeout 5, failure threshold 36 | Startup probe: `path`, `initialDelaySeconds`, `periodSeconds`, `timeoutSeconds`, `failureThreshold`. An empty `initialDelaySeconds` is omitted. |
| `probes.readiness` | `path: /health/ready`, initial delay 15, period 10, timeout 5, failure threshold 6 | Readiness probe with the same keys. Runs the health checks tagged `ready`. |
| `probes.liveness` | `path: /health/live`, initial delay 30, period 20, timeout 5, failure threshold 6 | Liveness probe with the same keys. Runs no dependency checks. |
| `podAnnotations` | `{}` | Extra pod annotations, rendered through `tpl`. |
| `strategy` | `{}` | Deployment update strategy, rendered under `spec.strategy` when set (for example `type: Recreate` for a ReadWriteOnce volume). Empty renders `type: Recreate` when the pod mounts a claim that two pods cannot share (`ReadWriteOnce` without `singleNodeCluster`, or `ReadWriteOncePod`), so an upgrade does not stay waiting for the volume; the API is down between the old pod and the new one. Otherwise it renders no `strategy` key, so the Kubernetes default applies. |
| `tmp.sizeLimit` | `64Mi` | Size limit of the `emptyDir` mounted at `/tmp`. Empty renders no limit. |
| `serviceAccountName` | `""` | Pod service account; the chart creates none. Empty mounts no service account token. |
| `extraEnv`, `extraEnvFrom` | `[]` | Consumer environment entries and sources. `extraEnv` may not set `ASPNETCORE_HTTP_PORTS`, `LARI_ENCRYPTION_KEY` `ConnectionStrings__Mongo` or `ConnectionStrings__Redis`. `extraEnvFrom` is rendered through `tpl`. |
| `extensionRolloutNonce` | `""` | Restart marker for changed literal `extraEnv` values. |
| `extraVolumes`, `extraVolumeMounts` | `[]` | Additional volumes and mounts. `extraVolumes` is rendered through `tpl` (see [Consumer extension points](#consumer-extension-points)). |
| `nodeSelector`, `tolerations`, `affinity` | `{}`, `[]`, `{}` | Pod scheduling. |
| `autoscaling.enabled`, `minReplicas`, `maxReplicas`, `targetCPUUtilizationPercentage`, `targetMemoryUtilizationPercentage` | `false`, `1`, `5`, `80`, `80` | CPU and memory HorizontalPodAutoscaler; `replicaCount` is not rendered while enabled. |
| `config.deployment.mode`, `config.runs.eventBus`, `config.runs.orchestration`, `config.holds.mode`, `config.dataProtection.keysPath` | `auto`, `auto`, `auto`, `auto`, `` | Replicated mode and its switches; see [Replicas](#replicas). |
| `storage.objectStorageOnly`, `storage.persistence.singleNodeCluster` | `false`, `false` | Replica guard acknowledgements: files only in object storage, or every replica on one node. |

The Deployment sets the container port to 8080, mounts an `emptyDir` (64 Mi) at `/tmp` for the
read-only root filesystem, and loads `envFrom` in this order: chart ConfigMap, `extraEnvFrom`,
then the API Secret.

### Replicas

`replicaCount` above 1 (or `api.autoscaling.enabled`) puts the release in replicated mode (`api.config.deployment.mode: auto`; `single` and `replicated` force it). The render then fails unless the state is shared, and the message names the value to set:

- `api.config.persistence.provider` is `mongodb` or `postgresql`, not `memory`.
- Redis exists: the bundled one, `api.secrets.redisConnectionString`, or `api.secrets.existingSecret` together with `api.config.persistence.redis.required=true` (the chart cannot read a Secret; the host then refuses to start without the string).
- `api.config.runs.eventBus` is not `memory`, `api.config.runs.orchestration` is not `single-node` and `api.config.holds.mode` is not `local`.
- `api.storage.persistence` is a claim every replica can mount: `accessModes: [ReadWriteMany]`, or `singleNodeCluster: true` when every replica runs on one node, or the volume is off with `api.storage.objectStorageOnly: true`. When the cluster is reachable the chart also reads an existing claim and rejects one that is not `ReadWriteMany`.
- `api.workspace.persistence` is a claim every replica can mount too (`accessModes: [ReadWriteMany]`, or `existingClaim` with `existingClaimAccessMode: ReadWriteMany`, or `singleNodeCluster: true`); it cannot be turned off and `objectStorageOnly` does not excuse it. The render reports the problems of both volumes in one failure. An existing claim is read too when the cluster is reachable.
- `api.config.chat.quotaStore` is not `local`.
- `api.config.deployment.mode: single` with several replicas is a contradiction.
- `api.config.runs.sequenceAllocator` is not `local`. The render does **not** reject `api.config.accessCache.mode: process` (or `off`) with several replicas, because the host only warns: with `process` a revoked access can live on the other pods for up to `l1TtlSeconds`; `auto` is `redis` here since a replicated release always has Redis. `api.config.moduleStoreCache.ttlSeconds` is the longest a module disabled on one pod keeps working on the others.

The chart also sets `Lari__Deployment__MultiReplica=true` and a shared data-protection key ring (`<workspacePath>/.dataprotection` on the shared workspace volume, override with `api.config.dataProtection.keysPath`). [values-examples/replicated.yaml](values-examples/replicated.yaml) is a working two-replica profile and [values-examples/eks-efs.yaml](values-examples/eks-efs.yaml) the Amazon EKS one with EFS.

The bundled Redis of a replicated release is sized for the run event bus (`redis.eventBus.maxmemory: 512mb`, container limit `768Mi`, instead of `redis.maxmemory` and `redis.resources`); the sizing rule is in [Persistence](../../docs/persistence/index.md#the-redis-event-bus-bounds-notification-and-the-feed).

#### Alert rules

`observability.alerts.enabled=true` (default false) renders **all** alert rules: the groups generated from the metric inventory (`files/observability/alerts/lari-alerts.yaml`: platform, models, API, access cache, RAG, memory and infrastructure, 37 rules today; the list, thresholds and runbooks are in [Alert rules and runbooks](../../docs/operations/alerts.md)) and the Redis rules below. The recording rules of the Rightsizing dashboard (`files/observability/rules`) are always in the same ConfigMap, whatever the switch says. Compose has the equivalent switch `LARI_ALERT_RULES_DIR`. Nothing is routed anywhere: there is no Alertmanager in the bundled stack.

#### Redis memory alerts

`observability.alerts.enabled=true` renders the Redis alert rules (memory above 80 and 95 percent, delta shedding, Redis unreachable, feed lag): a rules file the bundled Prometheus loads (it needs the bundled Prometheus or `observability.alerts.prometheusRule.enabled`), and with `observability.alerts.prometheusRule.enabled=true` a `PrometheusRule` object for an operator's own Prometheus (it needs the `monitoring.coreos.com/v1` API, or `observability.alerts.prometheusRule.forceRender=true` for `helm template`). The bundled stack has no Alertmanager: the rules show as firing in Prometheus and in Grafana's alert list. The metrics, the rules and the health check are in [Redis memory and event bus alerts](../../docs/operations/redis-alerts.md).

Event streaming with several replicas: the event observer reads the shared event bus on every
instance that has it enabled, so a Kafka sink would produce each event once per replica (with the Redis event bus the feed is split into partitions with one reader each, so this no longer applies there). Run one
forwarder release (a second release of this chart with `replicaCount: 1` and
`extraEnv: [{name: Lari__Streaming__ObserverEnabled, value: "true"}]`) and set
`Lari__Streaming__ObserverEnabled=false` through `extraEnv` on every other release. See
[Event streaming](../../docs/streaming/index.md#event-delivery-and-multi-instance-behavior). The
reference API image does not register a Kafka sink; the key applies to hosts that do.

### Web (`web.*`)

| Key | Default | Effect |
| --- | --- | --- |
| `enabled` | `true` | Renders the web resources. |
| `fullnameOverride` | `""` | Resource name; default `<release>-frontend`. |
| `image.repository`, `image.tag`, `image.pullPolicy` | `lari-oss-web`, `""` (required), `IfNotPresent` | Web image. An empty tag fails rendering. |
| `config.apiUrl` | `http://localhost:8080` | Written to the ConfigMap `config.js` as `window.__LARI_CONFIG__.apiUrl`. |
| `service.type`, `service.port` | `ClusterIP`, `80` | Web Service port; the container listens on 8080 (named port `http`, which the Service `targetPort` and the probes use). |
| `ingress.enabled`, `className`, `annotations`, `hosts`, `tls` | `false`, `""`, `{}`, `[]`, `[]` | Web Ingress; `hosts` must be non-empty when enabled. |
| `resources` | requests 50m CPU / 64Mi, limits 250m CPU / 256Mi | Web container resources. |
| `securityContext` | `runAsNonRoot: true`, `runAsUser: 101`, `runAsGroup: 101`, `allowPrivilegeEscalation: false`, `readOnlyRootFilesystem: true`, drop `ALL` (no `add`), `seccompProfile: RuntimeDefault` | Web container security context. `capabilities.add` is rejected at render time. |
| `podSecurityContext` | `runAsNonRoot: true`, `runAsUser: 101`, `runAsGroup: 101`, `seccompProfile: RuntimeDefault` | Web pod security context. |
| `probes.readiness` | `path: /`, initial delay 10, period 10, timeout 5, failure threshold 6 | Readiness probe: `path`, `initialDelaySeconds`, `periodSeconds`, `timeoutSeconds`, `failureThreshold`. |
| `probes.liveness` | `path: /`, initial delay 20, period 20, timeout 5, failure threshold 6 | Liveness probe with the same keys. |
| `podAnnotations` | `{}` | Extra pod annotations. |
| `serviceAccountName` | `""` | Pod service account; the chart creates none. Empty mounts no service account token. |
| `extraEnv` | `[]` | Extra environment entries; may not set `LARI_RUNTIME_CONFIG_MODE`. |
| `extraVolumes`, `extraVolumeMounts` | `[]` | Additional volumes and mounts. |
| `nodeSelector`, `tolerations`, `affinity` | `{}`, `[]`, `{}` | Pod scheduling; none of the keys is rendered while empty. |
| `autoscaling.*` | As for the API | HorizontalPodAutoscaler. |

The web image is based on `nginx-unprivileged`: it runs as the numeric user 101, listens on port
8080 and keeps its pid file and temporary paths under `/tmp`. The Deployment therefore runs with a
read-only root filesystem, all capabilities dropped (none added), privilege escalation disabled and
the `RuntimeDefault` seccomp profile. The chart mounts an `emptyDir` (16Mi) at `/tmp` and the
ConfigMap `config.js` at `/tmp/lari-runtime/config.js`; the document root is never written. Probes
and the Service target the named port `http`, so the container port change does not alter the
Service port (default 80) or any Ingress rule. A custom web image that still needs root or port 80
must override `web.securityContext`, `web.podSecurityContext` and the container port through its own
chart; added capabilities are not accepted. `web.extraVolumeMounts` must not mount over `/tmp`.

Rollout checksums: the API pod annotation `checksum/config` hashes the rendered API ConfigMap, so
any change to its content rolls the API pods. Upgrading from a chart version that hashed values
instead changes the annotation once and causes one rolling restart.

Service account tokens: no API, web or bundled store pod mounts one unless `api.serviceAccountName`
or `web.serviceAccountName` names an account. The optional Prometheus (with `kubeletScrape.enabled`)
and kube-state-metrics call the Kubernetes API with their own accounts.

## Consumer extension points

The chart can be used directly or as a versioned dependency under an alias.
Keep product-specific configuration and workloads in the consuming chart; use
the base values to select images and preserve resource names:

- `nameOverride`, `api.fullnameOverride`, and `web.fullnameOverride` control
  release-compatible names and selectors.
- `api.image` and `web.image` select the images built by the consumer.
- `api.secrets.existingSecret` delegates API Secret ownership to an existing
  Secret. It must contain `LARI_ENCRYPTION_KEY` and keys for any enabled
  providers. The name is rendered through `tpl`, so a consuming chart can pass
  a template such as `{{ .Release.Name }}-api-secrets`.
- `api.extraEnv` and `api.extraEnvFrom` add consumer-owned settings and
  references to existing ConfigMaps or Secrets. Put credentials only in a
  Secret and do not override `LARI_ENCRYPTION_KEY`,
  `ConnectionStrings__Mongo`, `ConnectionStrings__Redis`, or `ASPNETCORE_HTTP_PORTS`.
- `api.extraEnvFrom`, `api.extraVolumes` and `api.podAnnotations` are rendered
  through `tpl`, so a value can build a name from the release, for example
  `name: '{{ .Release.Name }}-extra-config'`, or add an annotation such as
  `checksum/extra-config: '{{ include "my-chart.configChecksum" . | quote }}'` so that a change
  in the consumer's ConfigMap restarts the pod. A value without `{{` renders exactly as before; a
  literal `{{` in these three values must be escaped (`{{ "{{" }}`). A template runs in the scope of
  this chart, so a helper it includes must be defined there or in the parent chart.
- `api.strategy` sets the Deployment update strategy. Empty is `type: Recreate` when the
  pod holds a claim two pods cannot share, so the old pod stops first. `api.tmp.sizeLimit` and
  `api.workspace.sizeLimit` limit the `/tmp` and the (non-persistent) workspace `emptyDir`
  volumes; the defaults are `64Mi` and no limit.
- `api.secrets.injectAllKeys: false` injects only `LARI_ENCRYPTION_KEY` and the keys listed in
  `api.secrets.allowedKeys` (each an optional `secretKeyRef`) instead of the whole Secret, so
  a Secret that another component shares keeps its other keys out of the pod. The default
  `true` keeps the whole-Secret injection.
- `api.ingress`, `web.ingress`, `api.extraVolumes`, `api.extraVolumeMounts`,
  `web.extraVolumes`, `web.extraVolumeMounts`, resource settings, autoscaling, and pod
  annotations let an operator adapt the base
  workload without adding domain-specific defaults here.

When `existingSecret` is set, the chart does not create its API Secret;
`api.storage.persistence.enabled` independently controls the PVC. The consumer
must preserve the same encryption-key bytes while changing Secret ownership.
Explicit `api.extraEnv` entries take precedence over `extraEnvFrom`;
do not place the encryption key in a lower-precedence source. Use a checksum in
consumer-managed pod annotations when external Secret rotation should restart a
pod.

The chart deploys the selected web image and serves runtime `config.js`; it does
not build or assemble frontend source. The image must support the documented
`LARI_RUNTIME_CONFIG_MODE=configMap` contract and browser-reachable `apiUrl`.

With `provider=memory` the community API composition uses in-memory identity,
runtime and persistence stores, so a pod restart loses its state; the default
(bundled or external MongoDB, see above) keeps them. With MongoDB
the core stores are durable, but the run event bus, run cancellation, vector storage
(Qdrant or in memory) and the memory-retention bookkeeping stay process-local. The PVC preserves
local uploaded files only. Treat this host as single-replica unless every store
and file backend required by the deployment is shared and durable.

The chart cannot inspect the content of an external Secret. Bump
`api.secrets.rolloutNonce` after changing either managed Secret inputs or the
contents of a referenced external Secret; this changes a non-secret
pod-template marker without publishing a digest of its contents.

## Offline validation

From the repository root run `bash scripts/validate-l4ri-app.sh`. It uses
synthetic values, lints the chart, checks the standalone render, validates the
generic consumer extension points and stable object/selector names, and checks
API-only mode. It does not contact Kubernetes. A successful render is not a
live upgrade or rollback test; for a cluster run see [Helm cluster verification](../../docs/operations/helm-cluster-verification.md).
