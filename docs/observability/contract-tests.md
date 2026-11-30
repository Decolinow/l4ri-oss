← [Observability](index.md) · [Documentation home](../README.md)

# Observability contract and live tests

`Lari/Lari.AI.Observability.Contract.Tests` checks the log and trace paths against the real backends instead of
fakes. Everything that needs Docker or a network is **off by default**: a plain `dotnet test` or a run of the test
executable skips those tests with a reason, and needs neither Docker nor network access.

| Category | Switch | Needs | What it covers |
| --- | --- | --- | --- |
| default | none | nothing | `DefaultRunGuardTests`: the gates are closed unless the switch is exactly `1`, and every contract or live test carries a gate attribute and its `Category` trait (a plain `[Fact]` in the gated classes fails the guard). |
| `Contract` | `LARI_OBS_CONTRACT=1` | Docker | Real Loki, real Tempo and the Alloy `validate` command in containers started with Testcontainers. |
| `Live` | `LARI_OBS_LIVE=1` | A Loki and a Tempo you operate | Live Loki push/query and Tempo readiness/search checks. Alloy validation runs only in the Docker-backed `Contract` category. |

## Contract category

Images default to the reference stack (`grafana/loki:3.6.11`, `grafana/tempo:2.9.0`, `grafana/alloy:v1.22.0`);
override with `LARI_OBS_LOKI_IMAGE`, `LARI_OBS_TEMPO_IMAGE` and `LARI_OBS_ALLOY_IMAGE`. Loki and Tempo run with the
configuration files in `Configs/` (single node, in-memory ring, temporary storage, structured metadata and OTLP
label mapping enabled).

| Test | Proves |
| --- | --- |
| Direct sink push | The Loki sink body is accepted (gzip and uncompressed) and queryable: `service_name`, `deployment_environment` and `level` are index labels; `trace_id`, `tenant_id` and `correlation_id` are structured metadata (not labels) and filterable; sink counters say `sent=3`, `dropped=0`. |
| Rejected sample | A sample older than Loki accepts gets a 400; the sink drops it as `rejected` and does not retry. |
| OTLP sink to Loki | The OTLP log sink (`http/protobuf`) is accepted by Loki's native `/otlp/v1/logs` endpoint and the line is queryable by `service_name`. |
| Tempo | Spans exported over OTLP HTTP with the OpenTelemetry SDK are accepted and served by `/api/traces/{trace id}` with the service name. |
| Alloy validate | `alloy validate` accepts the reference pipeline (`Configs/alloy.alloy`: OTLP in, memory limiter, batch, Loki and Tempo out) and rejects a deliberately broken one. |

~~~bash
dotnet build Lari/Lari.AI.Observability.Contract.Tests
LARI_OBS_CONTRACT=1 dotnet run --no-build --project Lari/Lari.AI.Observability.Contract.Tests -- --filter-trait "Category=Contract"
~~~

Each test starts and removes its own containers (about a minute for the category, most of it Loki and Tempo
readiness). A run with the switch on and no Docker fails instead of skipping, so a CI job that asked for the
contract category cannot pass silently. `TESTCONTAINERS_RYUK_DISABLED=true` avoids pulling the Ryuk reaper image on
hosts that cannot reach its registry.

## Live category

~~~bash
LARI_OBS_LIVE=1 LARI_LOKI_URL=http://loki:3100 LARI_TEMPO_URL=http://tempo:3200 \
  dotnet run --no-build --project Lari/Lari.AI.Observability.Contract.Tests -- --filter-trait "Category=Live"
~~~

| Variable | Meaning |
| --- | --- |
| `LARI_OBS_LIVE` | `1` enables the category. |
| `LARI_LOKI_URL` | Base URL of Loki. A live Loki test without it is skipped. |
| `LARI_TEMPO_URL` | Base URL of the Tempo HTTP API (port 3200 by default). A live Tempo test without it is skipped. |
| `LARI_LOKI_TENANT` | Optional tenant sent as `X-Scope-OrgID` on pushes and queries. |

The Loki test **writes** three log lines under a unique `service_name` (`lari-live-<random>`, environment
`live-test`) and reads them back; remove nothing, they age out with the retention of the target. The Tempo test
only reads (`/ready`, `/api/search`). Authenticated or TLS-terminated endpoints are not covered by these tests.
