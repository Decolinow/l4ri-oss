# Observability tools

Standalone scripts for the tests: size the cluster from measurements, read the error logs, and audit the quality of the telemetry itself. Node 20 or later or bash, no dependencies. They talk to Docker, `kubectl`, Loki, Tempo and Grafana only; nothing here changes a stack. The guide is [docs/observability/index.md](../../docs/observability/index.md).

| Script | What it does |
| --- | --- |
| `monitor-resources.sh` | Samples `docker stats` of a compose project (or `kubectl top pods --containers`) every N seconds into a CSV. |
| `summarize-resources.mjs` | Reads that CSV: per-container p50, p95 and maximum CPU and memory, a recommended Kubernetes requests/limits table, notes for Neo4j, MongoDB, Qdrant and Redis, and a `values.yaml` snippet for `helm/l4ri-app`. |
| `loki-errors.mjs` | Queries Loki for error and fatal logs in a window, groups them by message template and exception type (count, first and last seen), prints a table and writes Markdown or JSON. Secret-looking text is redacted. Exit code 1 when errors exist, so a harness can gate on it. |
| `audit-logs.mjs` | Quality audit of the logs in Loki: label cardinality, level distribution, volume per line and per minute, secret and personal-data patterns, correlation coverage, unstable templates, probe noise, duplicate failures. PASS, WARN or FAIL table; exit code 1 on FAIL. |
| `audit-traces.mjs` | Quality audit of the traces in Tempo: span names and counts, spans per trace, attribute keys per span, error status, oversized or secret-like attribute values, and the model-call spans (`chat <model>`: required GenAI and Lari attributes, token usage on successful calls, a run span as parent, a hashed tenant, content only when capture is on; FAIL on a raw tenant id or a missing attribute). |
| `dashboards/` | The Grafana dashboards: jsonnet sources and library (`src/`, `lib/`), the metric inventory (`metrics.json`) and the Node tools `build.mjs` (regenerate or `--check` the committed JSON with the pinned jsonnet, `--list-skipped`), `lint.mjs` (layout, units, palette, privacy, query rules), `check-metrics.mjs` (every metric and label of every query against the inventory and the inventory against the code, `--url` against a live Prometheus), CI runs lint, check-metrics, `rules.mjs --check` and `node --test scripts/tests/dashboards*.test.mjs` (and `build.mjs --check` when jsonnet is present). The Loki tokens are `agent_name`, `agent`, `error_code`, `run_id`, `session_id`, `tenant_hash`, `user_hash`. `rules.mjs` (generates the alert rules `lari-alerts.yaml` and the recording rules `lari-rightsizing.rules.yaml` from the inventory: `--write`, `--check`, `--list-skipped`, `--markdown`; the alerts are off by default, see [Alert rules and runbooks](../../docs/operations/alerts.md)), `fallback-render.mjs` (a labelled Node port of the library for machines without jsonnet; a test keeps it equal to the committed JSON) and `fetch-tools.mjs` (installs the pinned jsonnet and jsonnet-bundler into `.tools/`). Guide: [Dashboards](../../docs/observability/index.md#dashboards). |
| `validate-dashboards.mjs` | Runs every Prometheus query of the shipped Grafana dashboards (`helm/l4ri-app/files/observability/grafana/dashboards`) against a Prometheus (`--url`), with the Grafana variables substituted; exit code 1 when a query fails, `--require-data` also lists panels with no data yet. |

Every script can be called as a command by a harness or another tool. Loki and Tempo have no published port in the compose overlay; use the Grafana datasource proxy for Loki (`--url http://127.0.0.1:3001/api/datasources/proxy/uid/lari-loki --user admin:PASSWORD`, or `OBS_BASIC_AUTH=admin:PASSWORD`) or `kubectl port-forward svc/<release>-loki 3100:3100`. Tempo is published on `127.0.0.1:3200` by the compose `tracing` profile, and `kubectl port-forward svc/<release>-tempo 3200:3200` for the chart.

## Resources: sample, summarize, size

~~~bash
# compose project (`lariaiapi` for the community stack of `local-stack.sh`); run it during the load, stop with Ctrl+C
scripts/observability/monitor-resources.sh --project lariaiapi --interval 10 --output resources.csv
# a cluster (metrics-server is required for kubectl top)
scripts/observability/monitor-resources.sh --kubectl --namespace lari --interval 15 --duration 1800 --output resources.csv

node scripts/observability/summarize-resources.mjs resources.csv
node scripts/observability/summarize-resources.mjs resources.csv --json
~~~

CSV columns: `timestamp,container,cpu_percent,mem_usage_bytes,mem_limit_bytes,net_rx_bytes,net_tx_bytes,block_read_bytes,block_write_bytes` (100 percent CPU is one core). In `--kubectl` mode the network and block columns are 0 because `kubectl top` does not report them. The recommendation rule is requests = p95 plus 20 percent, limits = maximum plus 50 percent (`--request-headroom`, `--limit-headroom`), CPU rounded up to 10 m (requests) or 50 m (limits) and memory to 16 Mi or 32 Mi. It is a starting point: measure under the load you expect, and re-measure after ingesting a realistic corpus (Qdrant and Neo4j memory grow with it).

## Errors

~~~bash
node scripts/observability/loki-errors.mjs --url http://127.0.0.1:3100 --since 1h
node scripts/observability/loki-errors.mjs --url http://127.0.0.1:3001/api/datasources/proxy/uid/lari-loki --user admin:PASSWORD \
  --since 6h --format md --out errors.md
~~~

Options: `--service` (default `lari-api`), `--levels` (default `error,fatal,Error,Fatal`), `--from` and `--to` (ISO timestamps instead of `--since`), `--format table|md|json`, `--out FILE`, `--limit`.

## Audits

~~~bash
node scripts/observability/audit-logs.mjs --url http://127.0.0.1:3001/api/datasources/proxy/uid/lari-loki --user admin:PASSWORD --since 2h
node scripts/observability/audit-traces.mjs --url http://127.0.0.1:3200 --since 1h
~~~

The audits report; they do not decide. A WARN is a finding to review (for example a template that dominates the volume), a FAIL is a policy violation (a high-cardinality label, a secret-looking value).
