← [Documentation home](../README.md)

# Observability

This guide covers the framework packages for logs, traces, metrics and usage
analytics. They are building blocks for an application host. They do not
install a collector, dashboard, log store, alert rules or retention policy;
the reference stack below
is what the packages are designed to feed. For tests, [a compose overlay and optional chart templates](#turn-telemetry-on-for-a-test-stack) install a small Loki, Prometheus, Grafana and Tempo with provisioned dashboards; they are not a production deployment.

## Reference signal paths

| Signal | Path | Backend |
| --- | --- | --- |
| Logs | OTLP to Alloy (Path A, preferred) or the direct Loki sink (Path B, fallback) | Loki |
| Traces | OTLP to Alloy or a Collector | Tempo |
| Metrics | Prometheus scrape of a host endpoint (default) or OTLP push | Prometheus |

The built-in selector activates at most one remote log path. When an OTLP
endpoint is configured (and `Lari:Observability:Otlp:Logs:Enabled` is not
false) logs use OTLP. Otherwise, a configured Loki URL selects the direct sink.
If both are configured, OTLP wins and one warning is written. With neither,
the helper's default path is console only. Sinks added by the host through
`configureSinks` are separate and may add another remote path.

Elasticsearch is not a default and is not wired by
`ConfigureLariObservability`; a host that wants it calls `AddElasticSearchSink`
(see below), which does nothing unless
`Logging:ElasticSearch:Enabled=true`.

A validated reference pipeline for Alloy (OTLP in, memory limiter, batch, Loki and Tempo out) is `Lari/Lari.AI.Observability.Contract.Tests/Configs/alloy.alloy`; the same folder holds the single-node Loki and Tempo configurations used by the [contract tests](contract-tests.md). They are test fixtures and a starting point, not a production deployment: sizing, retention, authentication and TLS belong to your deployment.

Tenancy is a single Loki tenant: `tenant_id` is a structured field on every
record (when the request has one) and not a default label, so label cardinality
stays bounded. An operator can allow-list any event property through
`Logging:Loki:Labels` (at most 8 labels); allow-listing `tenant_id` or another
high-cardinality property would defeat that bound. Traces are sampled at 100 percent by default.

## Package ownership

| Package | What it provides | Host responsibility |
| --- | --- | --- |
| Lari.AI.Observability.Hosting | `ConfigureLariObservability`: one call that wires redacted console logging, the selected log path, request correlation, tenant and resource enrichment and OpenTelemetry traces and metrics. | Call it from the web host; provide the OTLP or Loki endpoint and, for scrape mode, map the Prometheus endpoint. |
| Lari.AI.Observability.Logging | Serilog setup, console output, redaction, log-level configuration, trace/span enrichment, `tenant_id` and `correlation_id` enrichers and middleware (the middleware accepts the id from the `X-Correlation-Id` request header when it is at most 64 letters, digits, `.`, `_`, `-` or `:`, otherwise generates one, and echoes it on the response; the tenant comes from the `lari:tenant_id` claim unless the host passes its own log-context provider). | Use through Hosting, or call `ConfigureLariLogging` directly. |
| Lari.AI.Observability.Logging.Sinks.Loki | A bounded, non-blocking Loki push sink: batching, retry with backoff, gzip, auth by secret name, custom CA, drop metrics. | Choose the Loki URL and secrets. |
| Lari.AI.Observability.Logging.Sinks.Otlp | OTLP log sink over HTTP/protobuf or gRPC with the shared resource attributes. | Run Alloy or a Collector. |
| Lari.AI.Observability.Logging.Sinks.ElasticSearch | Opt-in Elasticsearch sink. Needs `Logging:ElasticSearch:Enabled=true` and a URL. | Endpoint, credentials, index policy, retention. |
| Lari.AI.Observability.OpenTelemetry | ASP.NET Core and HttpClient tracing/metrics, runtime metrics, shared resource, OTLP exporters, sampling and exemplars. | Register the ActivitySource/Meter names for the capabilities in use. |

The community API host (`Lari.AI.Api`) is off by default and opt-in by configuration. With `Lari:Observability:Enabled` absent or `false` (shipped as `false` in its `appsettings.json`) it calls only `AddLariOpenTelemetry` with the runtime source and meter, and ships `OpenTelemetry:Exporter:Otlp:Enabled=false`, so it exports nothing until you opt in. With `Lari:Observability:Enabled=true` it calls `ConfigureLariObservability` instead (which registers OpenTelemetry itself, so exactly one path runs): redacted console logging, the selected remote log path, the `X-Correlation-Id` response header, tenant and resource enrichment and every `Lari:Observability:*` key below. Turning it on changes the console format to the documented `ConsoleOutputTemplate`. The reference API reads the scrape keys below itself; see [Scrape endpoint of the reference API](#scrape-endpoint-of-the-reference-api).

## Configure a host

~~~csharp
using Lari.AI.Observability.Hosting;
using Lari.AI.Runtime;

builder.ConfigureLariObservability(
    additionalActivitySources: [LariDiagnostics.ServiceName],
    additionalMeters: [LariDiagnostics.ServiceName]);
~~~

`ConfigureLariLogging` and `AddLariOpenTelemetry` keep working unchanged for
hosts that compose the pieces themselves. The configuration-driven
`AddLariOpenTelemetry(additionalActivitySources, additionalMeters)` overload reads
only `OpenTelemetry:Exporter:Otlp:Enabled` and `OpenTelemetry:Exporter:Otlp:Endpoint`,
keeps OTLP metric push (`otlp` mode) and has trace exemplars off; the
`Lari:Observability:*` keys below apply to `ConfigureLariObservability`, or to the
`AddLariOpenTelemetry(LariOpenTelemetryOptions, ...)` overload when a host maps them
itself.

| Key | Default | Meaning |
| --- | --- | --- |
| `Lari:Observability:Enabled` | true | Disables this helper's default remote log selection, correlation/resource enrichment and OpenTelemetry registration when false; console logging remains. The `configureSinks` callback still runs, so the host decides whether its custom sinks are registered. |
| `Lari:Observability:Environment` | host environment | `deployment.environment`. |
| `Lari:Observability:ServiceName` | host application name (assembly name) | `service.name` of logs, traces and metrics, for example `lari-api`. Also the Loki `service_name` label. |
| `Lari:Observability:ServiceVersion` | entry assembly version | `service.version`. |
| `Lari:Observability:Otlp:Endpoint` | none | Alloy or Collector. Fallback when unset: `OpenTelemetry:Exporter:Otlp:Endpoint`. |
| `Lari:Observability:Otlp:Logs:Endpoint`, `...:Traces:Endpoint`, `...:Metrics:Endpoint` | shared endpoint | Optional per-signal endpoint; each falls back to the shared `Otlp:Endpoint` (and its fallback). Send traces straight to Tempo while logs go to Alloy, or the reverse. Metrics are used only in `otlp` mode. |
| `Lari:Observability:Otlp:Logs:ExcludedProperties` | `RequestId,ConnectionId` | Event properties the OTLP log sink does not export as attributes (comma separated or array; setting it replaces the default, an empty value exports all). |
| `Lari:Observability:Otlp:Protocol` | `grpc` | `grpc` or `http/protobuf`. |
| `Lari:Observability:Otlp:Logs:Enabled` | true | False forces Path B. |
| `Lari:Observability:Traces:SamplingRatio` | 1 | Head sampling, 0 to 1, parent-based. |
| `Lari:Observability:Metrics:Mode` | `scrape` | `scrape` (no OTLP metric exporter; the host maps the endpoint) or `otlp`. |
| `Lari:Observability:Metrics:RequireScrapeEndpoint` | false | In `scrape` mode, refuse to start when the host declared no scrape endpoint (see below) instead of warning. |
| `Lari:Observability:Metrics:Exemplars` | true | Trace-based exemplars on histograms. |
| `Lari:Observability:CaptureContent` | false | Read by the runtime. When true the model-call span also carries the prompt and the response as truncated, redacted span events (see [Model calls](#model-calls)). Needs a registered `IModelCallContentScrubber`; the reference API registers the log redactor. Off by default: spans and metrics never carry content. |
| `Lari:Observability:ModelCalls:MaxContentLength` | 2000 | Characters kept per captured prompt or response (16 to 100000). |
| `Lari:Observability:ModelCalls:MaxLabelValues` | 50 | Distinct provider values and distinct model values the model metrics accept before more are recorded as `other` (1 to 1000). |
| `Lari:Observability:TenantHashSalt` | none | Optional salt of the tenant hash (`lari.tenant.hash` on spans, `TenantHash` in logs). |
| `Logging:Loki:Enabled`, `Logging:Loki:Url` | true, none | Path B. The sink is active only when `Url` is set and `Enabled` is not false. See the Loki key table below. |
| `Logging:ElasticSearch:Enabled` | false | Opt-in Elasticsearch sink. |

Per-signal endpoints share the protocol key. A signal with neither its own
endpoint nor the shared one does not export (a host with only
`Otlp:Traces:Endpoint` exports traces and keeps logs on the console or Loki).
With HTTP/protobuf the per-signal path (`/v1/logs`, `/v1/traces`,
`/v1/metrics`) is added to an endpoint that has no path.

Metrics have one path. `Metrics:Mode=otlp` together with a host that declares a
scrape endpoint in code (`LariObservabilityOptions.ScrapeEndpointEnabled`) is
rejected at startup so a series is never duplicated. The OSS packages do not add a Prometheus endpoint (the
exporter is still pre-release); a host in scrape mode maps its own (the reference API does: see the next section). A host
without one sets `Lari:Observability:Metrics:Mode=otlp`.

In `scrape` mode no OTLP metric exporter exists, so a host that maps no scrape
endpoint exports no metrics at all. `ConfigureLariObservability` therefore
checks at startup (a hosted service) and logs one warning when the host has not
declared an endpoint. A host declares it in one of two ways: call
`builder.Services.MarkLariScrapeEndpointMapped()` (before or after
`ConfigureLariObservability`), or call `app.MarkLariScrapeEndpointMapped()` on
the built host. Set
`Lari:Observability:Metrics:RequireScrapeEndpoint=true` to fail startup with an
`InvalidOperationException` instead of a warning. `otlp` mode and
`Lari:Observability:Enabled=false` never warn.

### Scrape endpoint of the reference API

The reference API can map a metrics scrape endpoint, opt-in twice: `Lari:Observability:Enabled=true` and `Lari:Observability:Metrics:Scrape:Enabled=true` (default `false`). The keys are read only by `Lari.AI.Api`; the Hosting package binder is unchanged.

| Key | Default | Meaning |
| --- | --- | --- |
| `Lari:Observability:Metrics:Scrape:Enabled` | false | Maps the endpoint and declares it to the startup diagnostic. Ignored while `Lari:Observability:Enabled` is not true. |
| `Lari:Observability:Metrics:Scrape:Path` | `/metrics` | Route of the endpoint; must start with `/`. Another path answers 404 (401 for an anonymous caller, because of the host's fallback authorization policy). |
| `Lari:Observability:Metrics:Scrape:Port` | none | When set, a request that arrived on another local port gets 404, so the scrape port can be kept off the ingress. The host must also listen on that port (`ASPNETCORE_HTTP_PORTS`; the chart does this). |

The endpoint is **anonymous**: scrapers carry no user token. Protect it with a network policy or the dedicated port and never expose it through the public ingress. With `Enabled=true` and `Scrape:Enabled=false` in `scrape` mode the startup warning described above appears once, which is the intended signal; set `Metrics:Mode=otlp` to push metrics instead.

**Status:** implemented. `Lari.AI.Observability.Hosting` references `OpenTelemetry.Exporter.Prometheus.AspNetCore` (pinned `1.18.0-beta.1`: the exporter has only pre-release builds on NuGet and this is the build released with OpenTelemetry 1.18.0) and offers the endpoint to any host: `ApiScrapeEndpointOptions.FromConfiguration`, `AddLariApiPrometheusScrapeEndpoint` and `MapLariApiScrapeEndpoint`. When both opt-ins are true the host calls `AddPrometheusExporter()` on the meter provider, registers its `IScrapeEndpointMapper` and maps `MapPrometheusScrapingEndpoint` on `Scrape:Path` (anonymous, 404 on any local port other than `Scrape:Port` when set), and declares the endpoint to the startup diagnostic. With the defaults no exporter is added and no route exists. A host that supplies its own `IScrapeEndpointMapper` (registered after the host's, last registration wins) replaces it, and a build without any mapper still refuses to start with `Scrape:Enabled=true`, naming the missing implementation. Verify manually with `curl http://<pod>:<port>/metrics` from inside the cluster: the body is Prometheus text (for example `lari_agent_runs_total` after a run). The Helm chart exposes these keys as `api.config.observability.*` (see the [chart README](../../helm/l4ri-app/README.md#values-reference)).

Validation errors name the key and never print its value. Secrets are
referenced by name (environment variable first, then configuration key); URLs
with embedded credentials are rejected.

## Redaction

With redaction enabled (the default), `ConfigureLariObservability` and
`ConfigureLariLogging` redact every event before it reaches the console or any
sink registered through their `configureSinks` callback, including the OTLP,
Loki and Elasticsearch sinks.
Registering a sink on a standalone Serilog `LoggerConfiguration` does not add
the redaction stage, and a bare configuration is unredacted and unsupported for
production. A host that composes its own logger calls
`LoggerConfiguration.WriteToRedacted(configuration, sinks => ...)`
(`LariLoggingExtensions`): it builds the sinks in an inner logger and wraps them
with the same `RedactingSink` and `Logging:Redaction:*` options as
`ConfigureLariLogging`, so every sink configured in the callback sees only
redacted events.

If redaction throws, `RedactingSink` drops the event, never forwards the
original and never throws into the caller. The drop is counted by the
`lari.logs.redaction.failures` counter (meter `Lari.AI.Observability.Logging`,
unit `{event}`) with the single tag `exception.type`, the exception type name.
The metric and the `SelfLog` line written at most once per minute carry the type
name only: never the event message, its properties or the exception message, so
nothing from the original event can leak. A rising count means a systematic
redaction fault, not missing logs. `ConfigureLariObservability` registers the
meter with OpenTelemetry automatically; a host that calls `AddLariOpenTelemetry`
directly passes `LariLoggingExtensions.RedactionMeterName` in
`additionalMeters`. No alert rule is shipped; alerting on the counter is
deployment-owned.

Defaults mask e-mail, CPF and CNPJ (formatted always, unformatted when the
checksum is valid), phone numbers,
Authorization and cookie headers, `sk-` and `sb_secret_` keys, JWT-shaped
tokens and key=value or query secrets (query keys such as `access_token`, `signature`, or any key ending in `_token`, `_signature`, `_secret` or `_password`, for example `hub.verify_token`), in message text, string property
values and exception text, and mask properties whose normalized name ends with `authorization`, `password`, `passwd`, `pwd`, `secret`, `token`, `apikey`, `cookie`, `setcookie`, `connectionstring`, `privatekey` or `accesskey` (`cancellationtoken` is exempt).

Configure with `Logging:Redaction:*` (`Enabled`, `PropertyDenyList`,
`PiiPatterns`, `DisabledPatterns`, `AllowedProperties`). Relaxing any default
requires `Logging:Redaction:Justification` of at least 10 characters.

Limits: redaction is pattern-based, so a secret in an unrecognized shape or an
identifier split across properties is not found; avoid logging secrets and
payloads. Destructured objects are capped at depth 3, 100 items and 8 KiB
strings, and redaction replaces a value nested deeper than 6 levels with `[truncated]`. The cost measured by the test suite is about 16 microseconds per
event in a Release build (about 21 in Debug); treat it as indicative, not a
guarantee.

## Testing a host

`builder.UseLariLogExportHandler(handler)` (call it before
`ConfigureLariObservability`) hands a fake `HttpMessageHandler` to the log
sinks: OTLP over `http/protobuf` and the direct Loki sink (the Loki body is
gzip by default). The sinks dispose it. Production hosts do not need it; gRPC
OTLP ignores it. `AddLokiSink(configuration, new LokiSinkDependencies { Handler = ... })`
is the same hook for hosts that compose the sink themselves.

A runnable example of a host observed in memory, with the redaction cases and the scrape endpoint, is the [observability showcase](../examples/observability-showcase.md).

## Health checks and chart probes

`AddLariWebApi()` adds the generic `self` health check, which is always healthy
and tagged `ready`. The anonymous `/health` endpoint runs every registered
health check except those tagged `status` only, `/health/ready` runs only checks
tagged `ready`, and `/health/live` runs no dependency checks. The Lari.AI
helpers do not register database, cache, model-provider or other external
dependency checks; a host adds and tags checks for the dependencies it needs to
include in readiness. The community API host also registers probes for the
System status screen (Redis, Qdrant, Neo4j, object storage, Loki and
Prometheus, tagged `status` only, run in the background every
`System:Status:ProbePeriodSeconds`; MongoDB and PostgreSQL are `ready` and
`status`). `System__Status__Probes__PrometheusUrl` names the Prometheus to probe
(`/-/ready`): the Compose observability overlay and the chart set it for the
bundled Prometheus, and the chart's Prometheus NetworkPolicy admits the API on
9090 for it.

The same tracker feeds the health row on each card of the Storage and health view, whose figures come from `IStorageStatisticsSource` services (see [Storage and health](../api/index.md#storage-and-health-apiadminsystemstorage)); they are cached and refreshed on request, not probed on a timer.

The `l4ri-app` chart probes `/health/live` for the API startup and liveness
probes and `/health/ready` for readiness, so readiness follows the checks a host
tags `ready`. Paths and timings are values (`api.probes.startup`, `readiness`
and `liveness`, and `web.probes.*`). `/api/lari/status` invokes
`ILariStatusService` and returns the status report with HTTP 200 to a signed-in
caller (an anonymous caller, such as a probe, receives only `{"status":"up"}`
with HTTP 200 and the service is not called); it does not evaluate the `HealthCheck` registrations. Earlier chart
versions used it for all three API probes; set the probe paths to it to restore
that behavior. The chart and health endpoint behavior are detailed in
the [host API guide](../web/host-api.md) and the
[application chart guide](../../helm/l4ri-app/README.md).

## OTLP log attributes

The OTLP log sink exports `trace_id` and `span_id` as native fields and every
other event property as a log attribute (Loki keeps them as structured
metadata). To keep that small it drops, after redaction, the properties in
`Lari:Observability:Otlp:Logs:ExcludedProperties` (default `RequestId`,
`ConnectionId`) and the Serilog `TraceId` and `SpanId` properties of an event
that carries the native fields (an event without a trace keeps them).
`SourceContext`, `tenant_id`, `correlation_id` and application properties stay, named in snake case (see [Log field names](#log-field-names)).
Using the sink directly: `OtlpLogSinkOptions.ExcludedProperties` and
`DropDuplicateTraceProperties`. The Loki and console outputs are not filtered.

The OTLP log sink also has queue and batching limits that are not read from
configuration (`OtlpLogSinkOptions`): `QueueLimit` 10,000 events (events beyond it are
dropped), `BatchSizeLimit` 512 and `BufferingTimeLimit` 2 seconds. The OTLP exporter has
no drop counter.

## Log field names

Message properties keep their PascalCase names in code (`RunId`, `TenantHash`); the Loki sink and the OTLP log sink write them as snake case (`run_id`, `tenant_hash`), so a field has one name in every backend. A name that already has an underscore, a dot or no capital letter is unchanged (`tenant_id`, `trace_id`, `service.version`); an acronym is one word (`HTTPStatus` becomes `http_status`). When two names collapse into one (`TenantId` next to `tenant_id`) the one that was already snake case wins. `Logging:Loki:PropertyNames` and `Lari:Observability:Otlp:Logs:PropertyNames` accept `SnakeCase` (default) or `Preserve` (the names as the code wrote them, for a downstream consumer that cannot change). This is a **breaking change for saved Loki queries**: see the CHANGELOG for the old to new table. A message that names a property in its template still renders it.

Two correlation fields are written by a log scope that wraps every run and resume (`RunLogScope`): `session_id` (the chat session of the run, when there is one) and `user_hash` (16 hex characters, `HMAC-SHA256(key, tenantId + 0x1F + userId)`, never the user id). `tenant_hash` (12 hex characters) is the same value the spans carry in `lari.tenant.hash`; the tenant admin screen shows it with a copy button (column "Log hash"). The `user_hash` key is `Lari:Observability:UserHashKey` (at least 32 characters, a secret): in Helm `api.config.observability.userHashKeySecretRef.{name,key}`, in Compose the commented `Lari__Observability__UserHashKey` line. Without a key no `user_hash` is written and the host logs one warning at startup; a key shorter than 32 characters fails startup. The Mongo index migration logs one Information summary per start and one Debug line per collection (L-7).

The Logs and traces dashboard builds its Loki expressions from one token table (`scripts/observability/dashboards/lib/matchers.json`; the same table is in `lib/lari.libsonnet` and `fallback-render.mjs`):

| Token | Log field |
| --- | --- |
| `agent_name` | `agent_name` |
| `agent` | `agent` (model-call lines) |
| `error_code` | `error_code` |
| `run_id` | `run_id` |
| `session_id` | `session_id` |
| `tenant_hash` | `tenant_hash` |
| `user_hash` | `user_hash` |

## Loki sink keys

All keys live under `Logging:Loki:`. Invalid values fail startup with a message that names the key.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | true | False disables the sink even when `Url` is set. |
| `Url` | none | Absolute http(s) base URL, for example `http://loki:3100`; the sink posts to `/loki/api/v1/push`. Credentials in the URL are rejected. |
| `TenantId` | none | Static `X-Scope-OrgID` header. Off by default (single Loki tenant). |
| `Labels` | `service_name`, `deployment_environment`, `level` | Allow-listed index labels, at most 8. Everything else is structured metadata. |
| `StructuredMetadata` | true | Send `trace_id`, `tenant_id` and similar fields as structured metadata. |
| `Queue:MaxEvents`, `Queue:MaxBytes` | 10000, 16 MiB | Bounds of the in-memory queue. |
| `Queue:DropPolicy` | `DropNewest` | `DropNewest` or `DropOldest`, applied when the queue is full. |
| `Batch:MaxEvents`, `Batch:MaxBytes`, `Batch:MaxWait` | 1000, 1 MiB, 2 s | Batch limits; they must not exceed the queue limits. |
| `MaxLineBytes` | 8 KiB | Longest pushed line (UTF-8 bytes), minimum 256. |
| `Compression` | `Gzip` | `Gzip` or `None`. |
| `Retry:MaxAttempts`, `Retry:InitialDelay`, `Retry:MaxDelay` | 5, 1 s, 30 s | Total attempts per batch (maximum 20) and exponential backoff. |
| `RequestTimeout`, `ShutdownTimeout` | 10 s, 5 s | One push request; flush deadline at shutdown. |
| `Auth:Scheme`, `Auth:SecretName` | `None`, none | `None`, `Basic` or `Bearer`; the secret is referenced by name and never configured inline. |
| `Tls:CaSecretName` | none | Name of a secret holding a PEM CA bundle to trust; certificate validation is never disabled. |

## Loki sink behavior

The sink never blocks the caller. Events go to a bounded queue (events and
bytes); when full the configured policy (`DropNewest` or `DropOldest`) drops and
counts them. Metrics on the meter `Lari.AI.Observability.Loki`:
`lari.logs.loki.sent`, `.dropped` (reason tag), `.retries`, `.queue_depth` and
`.batch_duration`. Failures are reported to the console at a limited rate and
never logged back into the sink. A missing secret disables the sink with one
warning.

## Elasticsearch (opt-in)

~~~csharp
builder.ConfigureLariLogging(logger => logger.AddElasticSearchSink(builder.Configuration));
~~~

Set `Logging:ElasticSearch:Enabled=true` and `Logging:ElasticSearch:Url`;
`IndexFormat` (default `lari-logs-{0:yyyy.MM.dd}`), `Username` and `Password` are
optional. A URL alone does not enable the sink. The sink maps these options to the Serilog
Elasticsearch sink with automatic index-template registration (`ESv8`) and basic
authentication when a username is set. Its tests check option mapping only, not a real
cluster, and the bounded queue and drop metrics described for the Loki sink do not apply
to it. Keep credentials in the host's secret mechanism.

## Runtime instruments

The runtime publishes activities and instruments through the
Lari.AI.Runtime ActivitySource and Meter, exposed as
LariDiagnostics.ServiceName. Add that name to both additionalActivitySources
and additionalMeters when a host wants runtime telemetry. The OpenTelemetry
helper intentionally has no dependency on Runtime and does not subscribe to
that source by default.

| Instrument | Kind | Meaning |
| --- | --- | --- |
| lari.agent.runs | Counter | Agent runs started. |
| lari.agent.run_outcomes | Counter | Terminal outcomes with agent and status tags; a run is counted once, when the runtime ends it. A run that pauses for approval is counted with the `waitingforapproval` status when the loop stops. |
| lari.agent.run_duration | Histogram | Elapsed agent-run duration, in seconds. |
| lari.run.iterations | Histogram | Iterations of a completed or capped run, by agent. |
| lari.run.tool_calls | Histogram | Tool calls of a completed or capped run, by agent. |
| lari.run.capped | Counter | Runs a limit capped, by `agent` and `limit` (`iterations`, `tool_calls`, `root_iterations`, `root_tool_calls`, `cost`, `repeated_tool_call`, `task_budget`, `duration`, `paid_tool_calls`); the terminal event carries the same value in `cappedBy`, except `paid_tool_calls`, which only refuses a call, and `duration` keeps the state `TimedOut`. |
| lari.tool.invocations | Counter | Tool calls of the run loop, counted once each when the outcome is known, tagged by `tool` (the tool name, at most 100 distinct values per process, then `other`; a name the model invented is `other` and takes no slot) and `outcome`: `ok`, `error` (the tool failed or returned an error result), `invalid_arguments` (rejected by schema validation), `denied` (authorization), `rejected` (the approval was rejected), `limited` (refused by a limit) or `not_visible` (the agent cannot see that tool). A call that pauses the run for an approval is counted when it is decided. A background tool never runs inside the run loop and is not counted here. Sum over `outcome` for the number of calls. |
| lari.model.* (purpose) | Counter, Histogram | The token and cost metrics and `lari.model.calls` carry a `purpose` tag (`lari.model.calls` only `chat` and `vision`; vision calls are not in the duration histograms). `lari.vision.images` counts the images sent to a vision model, with no tag. The tag values: `chat`, `compaction`, `embedding`, `entity_extraction`, `query_expansion`, `reranking`, `memory_graph_extraction`, `memory_graph_verification`, `vision`. Embedding tokens and cost are reported by the embedding usage tracker. No agent tag. |
| lari.dependency.up, lari.dependency.probe.duration | Observable gauges | The last System status probe of each dependency (1 up, 0 down) and its duration in seconds, tagged by `dependency`. Read from the in-memory probe tracker: no probe runs because of a scrape. |
| lari.store.size_bytes, lari.store.objects | Observable gauges | Size and object count of the stores from the Storage statistics (tag `store`), collected by the host 30 seconds after it starts and then every `System:Status:StorageCacheSeconds` (10 minutes); a scrape never collects, and a store whose source fails reports nothing. Needs `AddLariSystemStatus`. |
| lari.redis.* (INFO) | Observable gauges, counters | Redis connected clients, keyspace hits and misses, evicted and expired keys from `INFO`. |
| rag.ingest.documents, rag.ingest.duration, rag.ingest.chunks, rag.graph.entities | Counters, Histogram | Ingestion outcomes (`ready`, `failed`, ...; a scheduled retry is not counted), duration, chunks and extracted entities. No tenant tag. |
| rag.documents | Observable gauge | Documents by `status` and `warning` (for example `graph_incomplete`), counted by the catalog store (`CountDocumentsAsync`) every 60 seconds. |
| lari.memory.operations, lari.memory.search.duration | Counter, Histogram | Memory operations and search latency from a decorator around the composite memory service, which also opens a `memory.search`, `memory.write` or `memory.delete` span. |
| lari.memory.recall.duration | Histogram | Time of each stage of a memory search, by `stage` (`config`, `tiers`, `rank`, `graph`, `rerank`). Each is also a span `memory.recall.{stage}`. |
| lari.memory.graph.* | Counters, Histogram, Observable gauges | The memory graph (only with `Memory:Graph:Enabled`): `jobs` by `state` (`done`, `empty`, `failed`, `dead`, `skipped_budget`, `skipped_disabled`), `job.duration`, `items.dropped` by `reason` (`ungrounded`, `low_confidence`, `type`, `incompatible`, `negated_or_hypothetical`, `unverified`), `items.persisted` by `kind`, `enqueue.errors`, `view.requests` by `mode` and `scope` (`own`, `other`), and the gauges `queue.depth` and `queue.oldest_age` (read from the job store by the worker). The model calls are in `lari.model.*` with the `purpose` values `memory_graph_extraction` and `memory_graph_verification`. No tag and no log line holds memory text, a quote, an entity name or a model answer. |
| lari.memory.rerank, lari.memory.ranking.strategy, lari.memory.ranking.degraded, lari.memory.tier.errors, lari.memory.search.empty, lari.memory.search.results | Counters, Histogram | Memory retrieval quality. `rerank` counts searches by `outcome` (`applied`, `failed`, `unavailable`, `blocked`, `skipped`; on the last four the order is kept), `ranking.strategy` by the `strategy` that ran, `ranking.degraded` the searches that ran another strategy than the policy asked for (`requested`, `resolved`, `reason`: `graph_recall_disabled`, `ranker_not_registered`), `tier.errors` the failures of a tier (`tier`, `operation`), `search.empty` the searches with no result and `search.results` the number of memories returned. Closed vocabularies only: no tenant, user, agent, query or memory text. |
| lari.memory.vector.*, lari.memory.reindex.*, lari.memory.autoinject* | Counters, Histogram, Observable gauges | The vector tier outbox and the re-embedding runs: `vector.outbox` (saves whose vector write was queued, by `reason`), `vector.jobs` (attempts by `outcome` `done`, `retry`, `dead`, `skipped` and `kind` `write`, `backfill`, `reindex`), the gauges `vector.queue.pending` and `vector.queue.oldest_age_seconds` (Prometheus name `lari_memory_vector_queue_oldest_age_seconds`), `reindex.active` (runs pending or running), `reindex.completed` (by `outcome` and `mode`), and the automatic recall at run start: `autoinject` by `outcome` (`injected`, `empty`, `skipped`, `no_terms`, `error`) and `autoinject.tokens` (estimated tokens of the injected block). No tenant tag. |
| lari.evals.jobs, lari.evals.case.duration, lari.evals.cost | Counter, Histogram, Counter | Eval runs, kept apart from user traffic by the label `eval="true"` on every measurement: `jobs` by `outcome` (`completed`, `failed`, `cancelled`, `budget_exceeded`), `case.duration` (seconds one case took in one round) by `outcome` (`passed`, `failed`, `error`) and `cost` (estimated USD, label `currency`). Each case also runs inside a `lari.eval.case` trace span with the tags `eval`, `eval.case_id`, `eval.round` and `eval.outcome`. No tenant, case or text is a metric label. |
| lari.auth.login | Counter | Password sign-in by `outcome`: `success`, `failed`, `locked`. |
| lari.mcp.oauth.refresh | Counter | Token refreshes of OAuth-connected remote MCP servers, by `outcome` and `reason`: `success` (`ok`), `failure` (`transient`, `client_secret_unreadable`, or the error code the authorization server answered, such as `invalid_grant`) and `skipped` (`recent_failure`: inside the 15 second spacing after a failure; `lock_timeout`; `fenced`: another refresh already stored a newer token). No server name, tenant or user label; nothing about the token. Only exists while `Lari:Runtime:Mcp:OAuth:Enabled` is on and a server has been connected. |
| lari.tool.duration | Histogram | Tool call duration, with the same capped `tool` tag as `lari.tool.invocations`. |
| lari.agent.delegation_depth, lari.agent.run_failures | Histogram, Counter | Delegation depth at run start; failed runs by a closed `reason` vocabulary (`cancelled_by_system` is emitted when the system, not the caller, ends the run: the host cancels the token the orchestrator was given, for example at shutdown or a worker stop, and nobody asked for a cancellation; a cancellation requested by the caller, a budget stop (`budget_exceeded`), the maximum duration (`timeout`) and a lost lease are not counted as it; the decision is `RunCancellationOrigin` in the two orchestrators). |
| lari.runs.active, lari.approval.pending | Observable gauges | Runs by `state` and approvals waiting, from the run store (`CountActivityAsync`, cached 15 seconds). |
| lari.hook.executions | Counter | Hooks that ran, tagged by `outcome` (`completed`, `failed`, `cancelled`) and `action` (`ExecuteTool`, `BashCommand`, `Script`); counted with the `HookCompleted` and `HookFailed` run events. No hook name, tool, tenant or agent tag (at most nine series). Prometheus name `lari_hook_executions_total`. See [Hook run events](../runtime/hooks-and-placeholders.md#hook-run-events). |
| lari.guardrail.evaluations, lari.guardrail.layer_duration, lari.guardrail.cost | Counter, Histogram, Counter | [Guardrail](../security/guardrails.md) evaluations by `stage`, `verdict` (what the layers concluded) and `mode`; seconds per layer by `layer` and `outcome` (`completed`, `failed`, `timeout`); USD of decision-model checks by `provider`. No tenant, agent, tool or reason-code tag. |
| lari.workspace.usage | Histogram | Bytes a workspace holds, observed when a file tool checks a quota, tagged by `scope` (`session`, `tenant`). No tenant or user tag. Prometheus name `lari_workspace_usage_bytes`. |
| lari.approval.requests | Counter | Approvals of tool calls that wait for a person, inline in a run or as a background action, tagged by `outcome` only: `requested` (the call started to wait), then `approved`, `rejected` or `expired` (a background action nobody decided before its expiry). No run, user, tenant, tool or agent tag (four series). Prometheus name `lari_approval_requests_total`. |
| lari.approval.wait_duration | Histogram | Seconds an approval waited, from the request to the decision (or to the expiry sweep), in the buckets 1, 5, 15, 60, 300, 900, 3600 and 14400, tagged by `outcome` (`approved`, `rejected`, `expired`). An inline run approval is measured from the checkpoint written when the run paused; a second approval of the same model round measures from the first pause. Prometheus name `lari_approval_wait_duration_seconds`. |
| lari.background.actions | Counter | Background action state changes, counted once each when the store accepted them, tagged by `state` only: `requested`, `approved`, `rejected`, `cancelled`, `expired`, `succeeded`, `failed`. Prometheus name `lari_background_actions_total`. |
| lari.background.actions.oldest_pending_age | Observable gauge | Age in seconds of the oldest background action that waits for a decision, of any tenant (0 when none waits). The executor's sweep reads it from the store (`GetOldestPendingAsync`, an index-ordered read of one row), so it moves on the sweep interval and each replica with the executor reports the same value: use `max(...)`. A value that keeps growing means approvals pile up unseen. Prometheus name `lari_background_actions_oldest_pending_age_seconds`. |
| lari.rag.query.duration | Histogram | Seconds a collection search took (`DefaultRagManagementService.SearchAsync` and the agent and document searches built on it), tagged by `mode`: `vector`, `text` (the keyword source alone), `graph`, `hybrid` (vector with keyword) or `fusion` (any combination that includes the graph source). A search that fails records nothing, and a search with no usable source is not counted. No collection, tenant or query tag. Prometheus name `lari_rag_query_duration_seconds`. |
| lari.rag.query.results | Histogram | Number of results a collection search returned, in the buckets 0, 1, 3, 5, 10, 20 and 50, tagged by `mode` as above. A rising share of zero-result queries is the signal. Prometheus name `lari_rag_query_results`. |
| lari.rag.stage.duration | Histogram | Seconds one stage of a collection search took, tagged by `stage`: `hyde`, `vector`, `keyword`, `graph`, `graph_rescore`, `fusion`, `reranker` or `citations`. The source stages run at the same time, so their sum can exceed the search duration. Each is also a span `rag.{stage}`. Prometheus name `lari_rag_stage_duration_seconds`. |
| lari.rag.query.degraded | Counter | Collection searches in which a stage failed or was skipped, tagged by `stage`: `keyword`, `graph`, `graph-rescore`, `reranker`, `score-floor` (the minimum score was skipped because the scores were not on the scale it was set for) or `search` (no usable source). A search counts once per stage entry; the same entries are listed in the search summary the `search_knowledge_base` tool turns into a note. Prometheus name `lari_rag_query_degraded_total`. |
| lari.rag.vectorstore.refused | Counter | Calls refused because the vector store module the tenant chose has no registered factory (`reason` `no_factory`) or no configuration (`no_config`). The host default store is not used in their place. A warning is logged each time. |
| lari.store.duration | Histogram | Client-side seconds of a store command (buckets 1 ms to 10 s), recorded through the drivers, not by wrapping the stores. Meter `Lari.AI.Persistence` (registered by `AddLariOpenTelemetry`). Tags: `store` (`mongodb`, `postgresql`, `qdrant`, `neo4j`), `command` (MongoDB: `find`, `insert`, `update`, `delete`, `aggregate`, `count`, `findAndModify`, `getMore`, `other`; PostgreSQL: `select`, `insert`, `update`, `delete`, `other` from the first keyword of the statement; Qdrant: `search`, `upsert`, `delete`, `get`, `collection`; Neo4j: `read`, `write`, `run`) and `collection_group` (`billing`, `conversations`, `runs`, `identity`, `retrieval`, `memory`, `modules`, `other`; MongoDB and PostgreSQL map their collection and table names through a fixed map and a name that is not in it is `other`, so nothing a tenant or a module creates can add a series; Qdrant and Neo4j are always `retrieval`). See [Store latency](#store-latency). Prometheus name `lari_store_duration_seconds`. |
| lari.store.errors | Counter | Store commands that failed, with the same three tags as `lari.store.duration`. Prometheus name `lari_store_errors_total`. |
| lari.budget.outcomes | Counter | Budget decisions that touched a run, tagged by `outcome` only: `alert` or `exceeded`. See [Budget metric](#budget-metric). |
| lari.context.compactions | Counter | Context compaction passes of a run, tagged by `kind` (`proactive`, `reactive`) and `strategy` (`extractive`, `summarized`). Prometheus name `lari_context_compactions_total`. |
| lari.anthropic.thinking_blocks_dropped | Counter | Anthropic requests repeated once without their thinking blocks because a signed block was bound to a different prefix, tagged by `reason` (`binding_mismatch`). Meter `Lari.AI.Providers.Anthropic`; zero is the expected value, because the runtime clears the signed payload at compaction. Prometheus name `lari_anthropic_thinking_blocks_dropped_total`. |
| lari.model.calls | Counter | Model calls (one per model request of a run, for every provider), tagged by `provider`, `model` and `outcome` (`ok`, `error`, `cancelled`). See [Model calls](#model-calls). |
| lari.model.call.duration | Histogram | Duration of a model call from the request to the end of the stream, in seconds (buckets 0.1 to 120), tagged by `provider`, `model` and `outcome`. |
| lari.model.time_to_first_token | Histogram | Seconds from the request to the first text, reasoning or tool call of a streamed response, tagged by `provider` and `model`. |
| lari.model.tokens | Counter | Tokens the provider reported, tagged by `provider`, `model` and `direction` (`input`, `output`, `cache_read`, `cache_write`, `reasoning`). |
| lari.model.cost | Counter | Estimated cost of priced calls in the billing currency, tagged by `provider`, `model`, `currency`, `purpose` and `agent` (capped like `model`; `unknown` for supporting calls). Priced calls only. |
| lari.model.unpriced_calls | Counter | Calls that reported usage but have no price (their cost is unknown, not zero), tagged by `provider` and `model`. |
| lari.ledger.write_failures | Counter | Usage ledger rows the store did not accept at once, tagged by `outcome` (`parked`: kept in the durable outbox and replayed later; `lost`: neither written nor parked, which also logs an Error) and `purpose` (the ledger purpose name). A run never fails because of one. See [Billing and pricing](../core/billing-and-pricing.md#usage-ledger). |
| lari.ledger.outbox_pending | Observable gauge | Ledger rows parked in this instance's outbox, waiting for the store. Zero is the healthy value; a value that stays above zero means the ledger store is down or the replay cannot write. |
| lari.ratelimit.fallback | Counter | Rate-limited requests judged by the process-local limiter of the pod because the Redis rate limiter (`Lari:RateLimiting:Store=redis`) got no answer from Redis within 50 ms or an error; the limit is then per pod. Tagged by `policy` (`lari-auth`, `lari-runs`, `lari-fileupload`, `lari-rag-description`). Meter `Lari.AI.Distribution.Redis`. |

| lari.budget.holds.live | Observable gauge | Budget holds taken by this instance and not yet released (model calls in flight on this replica). |
| lari.budget.holds.refused | Counter | Calls refused by the budget hold store because they would cross a budget, tagged by `unit` (`tokens`, `currency`). |
| lari.budget.holds.fallback | Counter | Budget holds served by a fallback because the shared store did not answer, tagged by `to` (`durable`: the Redis layer served the call from the durable store; `local`: both failed and the hold was taken in this process, where replicas do not see each other's holds). |
| lari.budget.holds.mirror_dropped | Counter | Mirror entries of the Redis hold layer dropped because the queue to the durable store was full, or an entry kept failing. |
| lari.budget.holds.reconciled | Counter | Differences between the Redis hold layer and the durable hold store repaired by the reconciler, tagged by `kind` (`released_durable`, `mirrored`). |
| lari.budget.holds.verify_refused | Counter | Calls refused by the second committed-usage read made when a hold leaves little room under a limit. |
| lari.access.unknown_profile | Counter | Memberships that referenced an access profile that no longer resolves; the profile contributes nothing to the effective access. A rise means a profile was removed from the store while users still held it. |
| lari.budget.supporting_blocked | Counter | Supporting model calls (query expansion, reranking, entity extraction, context summarization) skipped because a budget is used up, tagged by `purpose`. |
| lari.budget.check_failures | Counter | Budget checks of supporting model calls that failed because the budget machinery threw, tagged by `purpose` and `outcome` (`allowed` when the call went ahead without a hold, `blocked` when `Lari:Billing:BlockSupportingCallsWhenBudgetCheckFails` is on). |
| lari.model.usage_unreported | Counter | Chat and supporting calls (summary, reranking, entity extraction, query expansion) whose provider reported no token usage, tagged by `provider` and `model`. The call is recorded with an estimate of its tokens (about four characters per token of the text sent and received; tool calls and tool results count too) and the ledger row is flagged `IsEstimated`, so budgets count it and the analytics show it under estimated calls; a call with no text at all stays `unavailable` with zero tokens. Each pair is also logged once per process. |
| lari.login_attempts.fallback | Counter | Failed-login counter calls served by the durable store because Redis did not answer, tagged by `operation` (`get`, `set`, `reset`). Meter `Lari.AI.Distribution.Redis`. |
| lari.redis.memory.used_bytes, lari.redis.memory.max_bytes, lari.redis.memory.used_ratio | Observable gauge | Redis `used_memory`, `maxmemory` (0 when unlimited) and their ratio (0 when unlimited), read every `Lari:Redis:EventBus:MemoryPollInterval`. See [Redis alerts](../operations/redis-alerts.md). |
| lari.redis.up | Observable gauge | 1 when the last call to Redis answered, 0 when it did not. |
| lari.redis.feed.lag, lari.redis.feed.pending | Observable gauge | Feed entries not yet delivered to the observer group, and delivered but not acknowledged, summed over the partitions. |
| lari.redis.bus.shed, lari.redis.bus.write_failures, lari.redis.feed.trimmed_unacked, lari.redis.lock.failures | Counter | Delta events dropped from the live tail above the high watermark; publishes Redis refused; publishes that found a feed partition at its hard cap; lock calls that failed because Redis did not answer. |
| lari.rollup.failures | Counter | Failures of the daily usage rollup job, tagged by `stage` (`day`: one day could not be built or stored; `verify`: the verification failed; `tenant`: a tenant's pass failed; `pass`: a whole pass failed). A failed day stays unrolled or dirty and is read from the raw rows until the next pass rebuilds it. No tenant or day tag. |
| lari.retention.rows_deleted | Counter | Raw usage rows deleted by the raw-row retention (`Billing:Analytics:Retention:RawDays`), tagged by `dataset` (`ledger` or `generation`). Zero while the retention is off. |
| lari.retention.unseen_rows_deleted | Counter | Raw usage rows that a retention delete removed beyond the rows it had checked against the rollup and the export (a row written during the delete). Zero normally; any value means rows that are in neither the rollup nor the export. |
| lari.retention.days_purged | Counter | UTC days whose raw rows the retention deleted; each was rolled up and exported before. No tenant or day tag. |
| lari.rollup.days_rolled | Counter | Days the rollup job built, tagged by `reason` (`missing`: never rolled before; `dirty`: marked dirty or an older schema; `recent`: one of the newest closed days, rolled again on every pass; `verification`: its row counts no longer matched the raw stores, which is how a late row after an outage is found). |
| lari.generation.cost | Counter | Cost of priced image, speech, video and avatar calls in the billing currency, tagged by `kind`, `provider`, `model` and `currency`. |
| lari.generation.usage | Counter | Successful image, speech, video and avatar calls costed by the cost-recording clients, tagged by `kind` and `outcome` (`recorded`, `unpriced` or `failed`; `failed` means the cost step failed, not the generation). No tenant, user, provider or model tag. See [Automatic recording](../core/billing-and-pricing.md#automatic-recording-of-generation-calls). |
| rag.preview.created / rag.preview.failed | Counters | Document preview successes and failures. |
| rag.preview.duration | Histogram | Document preview duration, in seconds. |
| rag.metadata.description.generated / rag.metadata.description.failed | Counters | Suggested document-description outcomes. |
| rag.metadata.description.duration | Histogram | Description-generation duration, in seconds. |
| rag.ingest.entity_extraction.failed | Counter | Document ingestions that failed during graph entity extraction; no tags. |
| rag.ingest.recovered / rag.ingest.retried / rag.ingest.failed_permanent | Counters | Ingestion recovery worker: documents it finished after a crash or restart, attempts it scheduled again, and documents it ended `Failed`; no tags. See [RAG](../rag/index.md). |
| lari.logs.redaction.failures | Counter | Log events dropped because redaction failed (meter `Lari.AI.Observability.Logging`, registered by `ConfigureLariObservability`); tagged by `exception.type` only. |
| lari.secrets.refused | Counter | Stored module secrets refused for use; tagged by module and refusal reason, never by secret value. |
| lari.cli.attempts / lari.cli.resume | Counters | CLI attempt outcomes and external-session resume outcomes. |
| lari.cli.attempt_duration / lari.cli.first_text | Histograms | Attempt duration and time to first text, in seconds. |
| lari.cli.bridge_calls | Counter | CLI tool calls through the MCP bridge, tagged by outcome. See [CLI agents](../runtime/cli-agents.md#metrics) for tag values and semantics. |
| lari.cli.gateway_requests | Counter | Requests the CLI metering gateway handled, tagged by `kind` and `outcome`. See [CLI agents](../runtime/cli-agents.md#metrics). |

Treat metric tags and trace attributes as operational metadata; do not add
tenant content, prompts, secrets or model output to telemetry.

### Runtime spans

The runtime starts four kinds of span on the `Lari.AI.Runtime` source. The names are stable (the model-call span name carries the requested model, `chat <model>`), unless the host opts into the GenAI names below.

| Span | Started | Tags |
| --- | --- | --- |
| `AgentRun` | When a run starts; also when a run continues after an approval or after a delegated child finished (then with `lari.run.resumed=true`, and without counting a new run in `lari.agent.runs`). | `lari.agent.name`, `lari.run.id`, `lari.session.id` (the run's session, else the workspace session it descends from; absent without one) |
| `ToolCall` | For each tool call the model loop executes, and for a call rejected by argument validation (status Error, `lari.error_code=invalid_arguments`, no argument value on the span). A call that is hidden, denied or rejected by an approval has no span, only an outcome on the counter. | `lari.tool.name`, `lari.tool.call_id`, `lari.error_code` on failure |
| `AgentDelegation` | For each delegation that starts a child run (model-driven, planned or made by a CLI agent through the bridge). | `lari.run.parent_id`, `lari.run.child_id`, `lari.delegation.target_agent_id`, `lari.tool.call_id` |
| `chat <model>` | For each model request of the loop, for every provider. Ends before the tool calls it asked for start. See [Model calls](#model-calls). | `gen_ai.*` and `lari.*` attributes of the call; never the prompt or the answer by default |

The run and tool spans also carry the OpenTelemetry GenAI attributes: `gen_ai.operation.name` (`invoke_agent` or `execute_tool`), `gen_ai.agent.name`, and on tool spans `gen_ai.tool.name` and `gen_ai.tool.call.id`.

A backend that builds its agent view from span names (Langfuse, Phoenix and others) needs the GenAI names `invoke_agent {agent}` and `execute_tool {tool}` in place of `AgentRun` and `ToolCall`. They are off by default, because saved queries match the names. Turn them on at start-up with `LariDiagnostics.UseGenAiSpanNames = true` or the `Lari.Observability.GenAiSpanNames` AppContext switch. The bundled Grafana dashboards query both names, so they work with either setting; update your own saved queries before you switch.

Tags carry names and ids only: never the prompt, a tool argument or result, the delegated task or a model answer. Delegations refused before a child run exists (depth, cycle or child limit) have no span; the run's events report them.

One run is one trace:

~~~text
AgentRun                       (root, or a child of the caller's current activity, such as a request span)
|-- chat <model>               model call (runtime), HTTP spans of the provider nest under it
|-- ToolCall
|-- AgentDelegation
|   `-- AgentRun               the child run
|       |-- chat ...
|       `-- ToolCall
`-- chat ...
~~~

The runtime sets the run's `AgentRun` span as the current activity around every step of its loop, because the ambient activity of an async iterator does not survive a `yield`. This is why the provider's own spans (the HTTP call, nested under the model-call span) and any span a tool opens nest under the run. The runtime records the model call itself, so a host does not need `UseOpenTelemetry` on the chat client and should not add it: it would count each call twice. The `AgentRun` span itself is a child of whatever activity is current when the caller reads the run stream, so a host that keeps its request span current while it iterates gets the run under the request. Spans a tool starts on its own threads, or after the tool returned, keep whatever parent that code gives them.

A CLI agent run opens `AgentRun` and one `AgentDelegation` per delegation made through the bridge; the process's own work is not traced by the runtime.

### Model calls

Every chat model call of the run loop, for every provider, goes through one place in the runtime, so a provider needs no code of its own to appear in the traces and metrics. Supporting calls (context compaction, query expansion, reranking, graph entity extraction) report tokens and cost to the same metrics through the usage recorder; they have no span. Image, speech, video and avatar generation report their cost to `lari.generation.cost`.

**The span** `chat <model>` (kind client, child of the `AgentRun` span) follows the OpenTelemetry GenAI conventions where they fit:

| Attribute | Meaning |
| --- | --- |
| `gen_ai.operation.name` | `chat`. |
| `gen_ai.provider.name`, `gen_ai.system` | The provider (module) name, for example `openrouter`. Both keys carry it: the convention renamed the first. |
| `gen_ai.request.model`, `gen_ai.response.model` | The model the agent asked for and the one the response reports. |
| `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens` | Tokens as the provider reported them. Absent when the provider reported no usage. |
| `gen_ai.usage.cache_read.input_tokens`, `gen_ai.usage.cache_creation.input_tokens` | Tokens read from and written to the prompt cache, under the convention names. |
| `lari.model.usage.cache_read_tokens`, `.cache_write_tokens`, `.reasoning_tokens` | Cached and reasoning tokens (informational subsets as reported; do not add them to input or output). |
| `gen_ai.response.finish_reasons` | The finish reason of the last update that had one (`stop`, `tool_calls`, `length`...). |
| `lari.agent.name`, `lari.tenant.hash` | The agent, and a 12 character hash of the tenant (never the tenant id). |
| `lari.session.id` | The session of the run (else its workspace session); absent when the run has none. A span attribute only: a session id is never a metric label. |
| `lari.model.streaming` | true. The loop always streams. |
| `lari.model.time_to_first_token_s` and the event `first_token` | Seconds to the first text, reasoning or tool call. |
| `lari.model.retries` | Times the request was sent again after the provider rejected the prompt for its length (the context is compacted and the same span continues). |
| `lari.model.cost`, `lari.model.cost.currency`, `lari.model.priced=false`, `lari.model.usage.partial` | The estimated cost; or that the model has no price; or that the usage is the last the provider reported before the call ended early. |
| `error.type`, the event `exception`, status Error | On failure: the exception type only, and `http.response.status_code` when the provider answered with one. A cancelled call is not an error (`lari.model.cancelled=true`). |

**No content by default.** The span and the metrics carry no prompt, system prompt, tool argument or answer, and the failure message is not attached either (it can contain provider output). `Lari:Observability:CaptureContent=true` adds the events `gen_ai.input` and `gen_ai.output` (attributes `gen_ai.input.messages` and `gen_ai.output.messages`) with the text cut to `Lari:Observability:ModelCalls:MaxContentLength` characters (the end of the prompt, which holds the newest turn, and the start of the response) and masked by the host's redactor (the reference API uses the log redactor, so secrets, tokens and addresses are masked as in the logs), plus the exception message. A host that registers no `IModelCallContentScrubber` captures nothing even with the setting on. Turn it on while debugging, not in production.

**Metrics.** One call is one `lari.model.calls` increment with the outcome and the `purpose` (`chat` for the model requests of a run, `vision` for the calls of `analyze_image`, `analyze_images` and `DescribeOnAttach`; a JSON answer that needs a repair is two calls), one duration and, for a streamed response, one time to first token. Tokens, cost and unpriced calls are recorded from the same accounting that writes the usage ledger, so they match the ledger and the `UsageRecorded` run events (including partial usage of a call that failed or was cancelled after the provider reported it). Cost is an estimate from list prices or an override, in the model's billing currency (label `currency`); a model without a price counts in `lari.model.unpriced_calls` and has no cost, never a zero one. Prometheus names: `lari_model_calls_total`, `lari_vision_images_total` (images sent to a vision model, no labels), `lari_model_call_duration_seconds_bucket`, `lari_model_time_to_first_token_seconds_bucket`, `lari_model_tokens_total`, `lari_model_cost_total`, `lari_model_unpriced_calls_total`, `lari_generation_cost_total`.

**Bounded labels.** The labels are `provider`, `model`, a fixed outcome or direction vocabulary and `currency`; a run, user or tenant id is never a label. Model ids are normalized (lower case, at most 64 characters of `a-z 0-9 . - _ : /`). Each process admits `Lari:Observability:ModelCalls:MaxLabelValues` (default 50) distinct providers and as many distinct models; every further value is recorded as `other`, so a typo or a per-request model name cannot create unbounded series. Values admitted earlier keep their series.

**How to read them.**

- *Is a provider healthy?* The error ratio `sum(rate(lari_model_calls_total{outcome="error"}[5m])) by (provider, model) / sum(rate(lari_model_calls_total[5m])) by (provider, model)`, then open a failed trace and read `error.type` and `http.response.status_code` on the span.
- *Is it slow?* The p50 and p95 of `lari_model_call_duration_seconds` by provider and model, and the time to first token (a slow first token is the provider's queue or a large prompt; a slow tail with a fast first token is a long answer).
- *What does it cost?* `rate(lari_model_cost_total[1h]) * 3600` by model is the cost per hour; `lari_model_tokens_total` by direction is the volume. A model in `lari_model_unpriced_calls_total` spends money these numbers cannot see: add a price (Admin, Pricing).
- *Why one call?* Cached tokens: `cache_read` against `input` shows how much of the prompt the provider served from its cache.

### Distribution spans

The gRPC transport of [distributed execution](../distribution/index.md) has its own `ActivitySource`, named `Lari.AI.Distribution.Grpc` (`DistributionDiagnostics.ServiceName`); a host adds that name to `additionalActivitySources` to see it. It starts one span per call on both sides of the transport, with `ActivityKind.Client` on the caller and `ActivityKind.Server` on the worker, so the two link through the ambient trace context even across processes.

| Span | Started | Tags |
| --- | --- | --- |
| `ModuleInvocation`, `ModuleInvocation.Stream` | The control plane's outbound unary or streaming `InvokeModule` call; also the worker's inbound side. | `lari.distribution.target`, `lari.distribution.capability`, `lari.distribution.operation`; on a retried unary call also `lari.distribution.retry_count` |
| `ControlPlaneQuery` | A worker's `QueryControlPlane` call; also the control plane's inbound side. | `lari.distribution.target`, `lari.distribution.capability`, `lari.distribution.query` |

The tags carry names only, never a payload or a claim. The transport publishes no metrics of its own.

### Budget metric

`lari.budget.outcomes` (counter, unit `{event}`, meter `Lari.AI.Runtime`) counts budget decisions that touched a run. It has one tag, `outcome`, so the series count is two and no tenant, user, agent or budget id is a label:

| `outcome` | Counted when |
| --- | --- |
| `alert` | A budget crossed its alert threshold as a run started (once per run, with the `BudgetAlert` run event). |
| `exceeded` | A budget stopped a run: refused at admission, or the run ended on a budget breach (a token hold that does not fit, a hard cap, a per-conversation limit). Once per stopped run, with the `BudgetExceeded` run event. |

A run can count both: an alert at admission, then a stop later. The metric is not a usage total: use the usage analytics for amounts. In Prometheus the series is `lari_budget_outcomes_total{outcome="..."}`.

### Access cache metrics

Present when the access cache is on ([Persistence](../persistence/index.md#access-cache-redis)). Meter `Lari.AI.Runtime`, with no tenant, user or profile label.

| Instrument | Tags | Counts |
| --- | --- | --- |
| `lari.access.cache.requests` | `layer` (`l1`, `l2`, `store`), `outcome` (`hit`, `miss`) | Effective-access lookups. |
| `lari.access.cache.invalidations` | `reason` (`profile`, `membership`, `account`, `tenant`) | Invalidations requested by a write. |
| `lari.access.cache.invalidation_failures` | none | Invalidations Redis could not take. Alert on a rise: until the remembered bump is flushed, other replicas may serve an entry for up to the L2 lifetime. |
| `lari.access.cache.fallback` | `operation` (`get`, `populate`, `invalidate`) | Redis calls that failed or were skipped because the circuit is open; the stores answered. |
| `lari.access.cache.populate_skipped` | `reason` (`pressure`, `epoch_changed`) | Entries not cached. |
| `lari.access.cache.epoch_regressions` | none | The shared layer answered with an epoch older than one already seen (flushed or restored). The host bumps the epoch once, drops the tenant's in-process entries and answers from the stores for that request. A rise means Redis lost its data or was restored from a backup. |
| `lari.security.audit.write_failures` | none | Audit entries of a committed access change that could not be stored after three attempts (the change itself succeeded; the entry is logged at error level with its full content). Alert on any increase. |
| `lari.access.cache.tamper` | none | Values that failed their integrity check or did not match the request. A sustained rate means someone writes to the Redis keys. |
| `lari.access.cache.resolve.duration` | `source` (`l1`, `l2`, `store`) | Histogram of lookup duration in ms. |
| `lari.access.cache.l1.entries` | none | Gauge: entries in the in-process layer. |
| `lari.access.cache.subscribe_failures` | none | Redis meter: failed attempts to (re)subscribe to the invalidation channel. |

In Prometheus a dot becomes an underscore and a counter gets `_total` (for example `lari_access_cache_requests_total`); the duration histogram is `lari_access_cache_resolve_duration_milliseconds`.

### Store latency

`lari.store.duration` and `lari.store.errors` (meter `Lari.AI.Persistence`) measure the commands the durable stores send, from the client side, through the drivers and clients (no store class is wrapped):

- **MongoDB.** `AddLariMongoPersistence` subscribes to the driver's command events (`CommandStartedEvent`, `CommandSucceededEvent`, `CommandFailedEvent`) through the client settings' cluster configurator, chaining any configurator that is already set. The started event names the collection, which the finished events do not, so the labels of a request are kept by request id until it finishes (bounded at 10,000 requests in flight; a command whose started event was not kept is counted in the `other` group).
- **PostgreSQL.** Npgsql 10 publishes its own meter (`db.client.operation.duration` and the connection pool instruments), but its measurements carry no statement kind and no table group, and Npgsql has no command interceptor. `AddLariPostgresPersistence` therefore builds the data source with Npgsql's tracing hooks: the enrichment callback of a command (and of a batch) sets the command kind and the group from the statement text, and one activity listener on the `Npgsql` source records the duration and the error status when the command's activity stops. The listener asks for the activity's data, so a command creates an activity even when no trace pipeline subscribes to the `Npgsql` source (nothing is exported unless a host adds that source itself). A data source a host registers before `AddLariPostgresPersistence` (the registration is `TryAdd`) carries no hooks and is not measured. The `Npgsql` meter itself is added to the metrics pipeline (`AddMeter("Npgsql")`, tested in `OpenTelemetryPlanTests`), so the connection pool instruments (`db.client.connection.count`, `db.client.connection.max`, `db.client.connection.pending_requests`) reach the scrape and the PostgreSQL pool panel of Infrastructure (D5-33) reads them. The Prometheus names were derived and not yet seen on a live scrape.
- **Qdrant.** `QdrantVectorStore` times each of its public calls (`search`, `upsert`, `delete`, `get`, `collection`) around the client call; the collection name, which is tenant-derived, is never a label. A call that throws counts an error; a collection that does not exist, which the store answers with null or an empty result, is not an error.
- **Neo4j.** All the Neo4j stores share one `IDriver`, which the module registers wrapped in a `System.Reflection.DispatchProxy` (`Neo4jDriverMetrics`, also for the per-tenant driver the graph store factory creates). The session's `ExecuteReadAsync` (`read`), `ExecuteWriteAsync` (`write`) and `RunAsync` (`run`) are timed from the call to the end of the returned task; a `run` ends when the server answers the query, not when the caller has read the result stream, and the queries inside a transaction are part of its `read` or `write`. Everything else on the driver and the session is forwarded untouched, and the caller sees the same task and the same exception.

The vocabularies are fixed in `StoreMetricLabels`: the command is one of the listed names and anything else is `other`; a MongoDB collection or PostgreSQL table name goes through a map to one of eight groups and a name that is not in the map is `other`. A collection or table name, a statement or a tenant is never a label, so the series count is bounded (a few hundred series at most, in practice far fewer).

The RAG preview, description, ingestion and graph entity-extraction outcome
counters have no tags, except that successful description generation carries the
description model (`model`, not normalized or capped). A tenant is never a metric
label (it used to be the raw tenant id on these counters; it was removed with no
fallback): per-tenant questions are answered from the usage ledger and the logs,
where the tenant is hashed. The duration histograms have no tags.

The generic OpenTelemetry helper also accepts names for other package or
application sources. For example, a host using distributed execution can
register the Distribution package's source name (`Lari.AI.Distribution.Grpc`, with the `ModuleInvocation`, `ModuleInvocation.Stream` and `ControlPlaneQuery` spans; the package defines no meter) as documented in
[Distribution](../distribution/index.md).

## Application run trace view

The shared community web package includes the /runs/:runId route and RunTraceView.
It projects Lari.AI AgentRunEvent records into an application timeline and
delegation tree. It is distinct from an OpenTelemetry trace viewer, which
shows exported spans in Jaeger, Grafana Tempo or another OTLP-compatible
backend. See [Shared frontend and host extensions](../frontend/index.md)
for the shared web package boundary.

The timeline shows what the run was asked and what it answered: the `RunStarted`
event carries the user message (`input`) and the `RunCompleted` event the final
response (`output`), each clipped to 4,000 characters with a flag
(`inputTruncated`, `outputTruncated`). The clip is applied before the event is
persisted or published, so the stored and streamed copies are the clipped ones.
The text is run content with the same readers and permissions as the other run
events; it is never copied into a span attribute, a metric label or a log entry
(the `CaptureContent` switch above governs the model-call span events only).

## Usage analytics API

The generic Web package exposes GET /api/admin/analytics/usage for an
Administrator in the current tenant. The default window is the trailing
30 days; since must be earlier than or equal to until. The report includes
totals, daily buckets, and groupings by agent, user, model, execution and
embedding purpose. It is built from the usage ledger (every chat call, embedding
and supporting model call), the generation rows and the sessions created in the
window, each attributed to the user, agent and model that made the call on the
day of the call.

The report reads no ledger row into the application. The whole UTC days of the window that were rolled up come from the daily rollups (`IUsageRollupStore`, MongoDB or PostgreSQL); every other day (the partial edge days, today, the grace window, days not rolled yet or marked dirty) comes from the stores' own aggregations (`IEmbeddingUsageStore.AggregateAsync`, `IGenerationUsageStore.AggregateAsync`, `IChatSessionStore.CountCreatedAsync`, a MongoDB `$group` or a PostgreSQL `GROUP BY`), and one accumulator folds both. `rolledDays` and `rawDays` in the report say how many days came from each path, and `?source=raw` forces the raw path, which must give the same figures. `Billing:Analytics:MaxLedgerRows` (default 5,000,000) bounds only the fallback fold of a store without in-database aggregation; the report then carries `ledgerTruncated = true` and the admin panel shows a notice. The daily rollup job ships off (`Billing:Analytics:Rollups:Enabled`); `GET /api/admin/analytics/usage/rollups` shows its state (last pass and verification, rolled and dirty days, the ledger outbox) and the `lari.rollup.*` metrics count the days it rolled and its failures. Calls that reported no usage show as `unavailableCalls`, never as free. See [Billing and pricing](../core/billing-and-pricing.md#usage-analytics).

Failed or cancelled model calls may carry partial usage: when a provider stream fails or is cancelled after it reported
usage, the run writes a ledger row with `IsPartial = true` and the real input and cache counts it had received. Those
tokens and their cost are a lower bound (output produced after the last report is not counted) and are included in the
totals.

### Supporting model calls

HyDE query expansion, reranking and graph entity extraction (batched, about one call per four chunks) are model calls made inside retrieval and memory. Each one is
written to the same ledger as embeddings (purposes `QueryExpansion`, `Reranking`, `EntityExtraction`, and `ContextSummarization` for the model call of a summarising context compactor) through
`IModelCallUsageRecorder`, attributed to the tenant, user, session, agent and RAG collection of the operation in progress
(`ModelCallUsageScope`, opened by RAG search and indexing and by memory search). Each row carries the provider, model, input
and output tokens, and a cost priced from the provider/model when a price is known.

- A call without a session is still billed to its tenant; a call outside any scope has no tenant and is not recorded.
- When the provider returns no token counts the row is kept with zero tokens, no cost and `UsageUnavailable = true`, so the
  call is visible (`UnavailableCalls` per purpose in the report; `EstimatedCalls` counts rows whose token count is an estimate) and is never counted as free.
- An unknown price leaves the cost unknown rather than zero.
- These rows count toward budgets and analytics even when the operation belongs to a session, and recording failures are logged
  without failing the search.
- The same usage is added to `lari.model.tokens` and `lari.model.cost` (and `lari.model.unpriced_calls`) by provider and model, with or without a tenant scope. These calls have no span and are not in `lari.model.calls` or the duration histogram, which count the run loop's model requests.

Hosts that register their own `IQueryExpander` pass the `IModelCallUsageRecorder` to `HydeQueryExpander` to bill HyDE.

## Turn telemetry on for a test stack

Two reference setups feed the packages above with Loki (logs), Prometheus (metrics), Grafana (dashboards) and, optionally, Tempo (traces). Both are for test clusters and laptops, not production: single replicas, filesystem storage, a 7-day Loki retention and a 15-day Prometheus retention. They share the Loki and Tempo configuration, the Grafana provisioning and the dashboards from [helm/l4ri-app/files/observability](../../helm/l4ri-app/files/observability).

### Compose

The overlay `Lari/Lari.AI.Api/compose.observability.yaml` adds Loki, Prometheus, cAdvisor and Grafana and sets the API's `Lari__Observability__*` and `Logging__Loki__Url` variables. With the helper script:

~~~bash
scripts/local-stack.sh update --observability      # recorded in the state file; a later plain `update` keeps it
scripts/local-stack.sh status                      # prints the Grafana URL
~~~

Grafana is published on `http://127.0.0.1:3001` only (`LARI_GRAFANA_PORT`), user `admin`, password `GRAFANA_ADMIN_PASSWORD` from the state file (`~/.local/state/lari-local/env` unless `LARI_STATE_DIR` says otherwise). Loki, Prometheus and cAdvisor have no published port; the API's metrics endpoint listens on port 9464 inside the compose network. `--no-observability` turns it off again; the volumes are kept until `recreate`. Without the script: `GRAFANA_ADMIN_PASSWORD=... docker compose -f compose.yaml -f compose.observability.yaml up -d` from `Lari/Lari.AI.Api`.

The overlay also sets the Prometheus `environment` label to `local` (edit `Lari/Lari.AI.Api/observability/prometheus.yml` if the API runs with another `LARI_OBSERVABILITY_ENVIRONMENT`), keeps 15 days of metrics with exemplar storage, scrapes Prometheus itself, always loads the recording rules of the Rightsizing dashboard (`helm/l4ri-app/files/observability/rules`), loads the [alert rules](../operations/alerts.md) only when `LARI_ALERT_RULES_DIR=../../helm/l4ri-app/files/observability/alerts` is set (off by default, no Alertmanager) and makes the Environment overview the Grafana home dashboard. Grafana always provisions the Tempo datasource; without the tracing profile it has nothing to answer.

Traces are optional: `COMPOSE_PROFILES=tracing LARI_OTLP_TRACES_ENDPOINT=http://tempo:4317 scripts/local-stack.sh update --observability` starts Tempo (query API on `127.0.0.1:3200`) and exports traces; `LARI_TRACES_SAMPLING_RATIO` sets the head sampling ratio. Only the traces signal gets an endpoint, so logs stay on the Loki sink: a shared OTLP endpoint would move logs to OTLP.

**Container CPU and memory.** cAdvisor reads the host cgroups and the Docker state read-only (it mounts `/`, `/var/run`, `/sys` and `/var/lib/docker` read-only, no `privileged`, and no `/dev/kmsg`); it is the lightest source that gives per-container CPU, memory, network and block I/O in Prometheus and works on a standard Docker engine. It lists every container of the engine, so the Infrastructure dashboard has a `project` variable that selects one compose project. `scripts/observability/monitor-resources.sh` gives the same numbers as a CSV without any stack.

### Helm

The chart keys are under `api.config.observability` (telemetry of the API) and `observability` (the optional backends); the full list with defaults is in the [chart README](../../helm/l4ri-app/README.md#observability).

~~~bash
helm upgrade --install lari ./helm/l4ri-app -f helm/l4ri-app/values-examples/defaults.yaml \
  -f helm/l4ri-app/values-examples/observability.yaml --set-string api.image.tag=... --set-string web.image.tag=...
kubectl port-forward svc/lari-grafana 3000:3000
kubectl get secret lari-grafana-auth -o jsonpath='{.data.admin-password}' | base64 -d
~~~

- **API telemetry** (`api.config.observability`): `enabled`, `serviceName` (default `lari-api`, the name the dashboards query), `environment`, `logLevel`, `metricsMode`, `scrape.*` (endpoint, path, dedicated port, `annotations` for pod-annotation discovery), `traces.samplingRatio`, `otlp.*` (protocol, per-signal endpoints, `endpointSecretRef`, `headersSecretRef`) and `loki.*` (`url`, `labels`, `tenantId`). Redaction stays on and has no switch. Labels that name tenants, users, runs, traces, spans, sessions or requests are refused at render time, as are credentials in a URL and a ratio outside 0 to 1.
- **Bundled backends** (`observability.stack.*`): Loki, Prometheus, Grafana (ClusterIP only, generated and retained admin Secret) and Tempo, each with a security context, resource limits, a small volume and an ingress NetworkPolicy. When the API's own URL or endpoint is empty it points at the bundled one. Prometheus scrapes every API pod through a headless Service and labels the series with the environment, scrapes itself, keeps 15 days (`stack.prometheus.retention`, with a 5Gi volume that was sized for 3 days: check the TSDB size panel after a real run) and always loads the ConfigMap `<prometheus>-rules` (the recording rules of the Rightsizing dashboard; with `observability.alerts.enabled` also the [alert rules](../operations/alerts.md)); `prometheus.kubeletScrape.enabled` adds the kubelet cAdvisor endpoint for per-container metrics and creates a ClusterRole. Grafana gets one ConfigMap per dashboard (`<grafana>-dash-<uid>`) and the Environment overview as its home dashboard.
- **ServiceMonitor** (`observability.serviceMonitor`): rendered only when the `monitoring.coreos.com/v1` API exists, or with `forceRender: true` for `helm template` and GitOps.
- **OTLP headers** come from a Secret into `OTEL_EXPORTER_OTLP_HEADERS`, which the OpenTelemetry SDK exporters (traces, metrics) and the Serilog OTLP log sink read. The log sink prefers `OTEL_EXPORTER_OTLP_LOGS_HEADERS` when it is set (it then wins entirely, the two lists are not merged). Both are comma separated `key=value` lists: keys are trimmed and must be HTTP header names, values are URL decoded, at most 20 entries and 8192 characters per value; a malformed list stops the host at start with a message that names the variable and the entry position, never a value. Header values are secrets: they are not logged, and one Information line at start lists the header names only. The chart injects only the shared variable (`headersSecretRef`); set `OTEL_EXPORTER_OTLP_LOGS_HEADERS` through `api.extraEnv` or your own Secret when logs need different credentials.

### Tail sampling collector

By default the API samples traces at the head (`api.config.observability.traces.samplingRatio`, parent-based): a trace is kept or dropped when it starts, so a low ratio drops error traces too. The chart can put an OpenTelemetry Collector with **tail sampling** in front of the bundled Tempo (`observability.stack.collector.enabled`, off by default, needs `observability.stack.enabled` and `observability.stack.tempo.enabled`). The API then samples every trace and sends them to the collector, which holds each one until it is complete and decides:

| Policy | Keeps | Value |
| --- | --- | --- |
| `errors` | every trace that has a span with status Error | none |
| `slow` | every trace at least this long | `slowThresholdMs` (default 30000) |
| `sample` | this fraction of the other traces | `keepRatio` (default 0.1) |

A trace is held for `decisionWaitSeconds` (default 10; spans that arrive later than that are decided alone) and at most `maxTraces` traces (default 50000) are held at once. With the collector on, the chart renders `Lari__Observability__Traces__SamplingRatio: "1"` and refuses any other `samplingRatio` ("the collector decides"); it also refuses an explicit `otlp.tracesEndpoint` (those traces would bypass the collector), while a shared `otlp.endpoint` keeps serving logs and metrics and the traces go to the collector. A host without the collector keeps head sampling exactly as before, and the API never depends on the collector: the exporter failure policy of the OpenTelemetry SDK is unchanged, so a collector that is down loses traces, not requests.

**Sizing.** The collector holds up to `maxTraces` times the average size of a trace in memory, plus the batch queue. Pick `maxTraces` so that this product stays well below the memory limit (`observability.stack.collector.resources.limits.memory`, default 768Mi for 50000 traces: about 10 KiB per trace if every slot fills, which a trace with model-call content does not fit; lower `maxTraces` or raise the limit for large traces). The `memory_limiter` processor refuses data at 80 percent of the limit, so an undersized collector drops traces instead of being killed. **One replica only**, because tail sampling needs every span of a trace in one process; the Deployment uses the `Recreate` strategy so that a rollout never runs two collectors side by side. **A pod restart loses the traces still being decided** (up to `decisionWaitSeconds` of traffic).

The image is `otel/opentelemetry-collector-contrib` at a pinned tag (0.165.0: checked against the Docker Hub registry, released more than two weeks before it was pinned, and its contrib manifest lists the `tail_sampling` processor). An empty tag and `latest` are refused. The Service is `<release>-collector` on 4317 (gRPC) and 4318 (HTTP); a NetworkPolicy admits the API pods only, and the Tempo policy admits the collector. The chart is checked offline: `scripts/validate-l4ri-app.sh` renders it and refuses each invalid value, and `scripts/tests/helm-collector.test.mjs` checks the sources without Helm. To confirm on a cluster that every error trace and about `keepRatio` of the others reach Tempo, send a batch of `local-echo` runs with a known share of failures (for example 100 runs, 10 failing) and count the traces in Tempo.

## Dashboards

Grafana loads eight dashboards into the folder "Lari". They are **generated**: the sources are jsonnet (`scripts/observability/dashboards`), the generated JSON in `helm/l4ri-app/files/observability/grafana/dashboards` is committed and shared by Compose (a mounted directory) and the chart (one ConfigMap per dashboard, one projected volume). Nobody edits the JSON by hand; the Grafana UI cannot save over them either (`allowUiUpdates: false`), so use "Save as" into another folder to customise one. The datasource uids are `lari-loki`, `lari-prometheus` and `lari-tempo`; every dashboard points at them through the hidden datasource variables `DS_PROMETHEUS`, `DS_LOKI` and `DS_TEMPO`. The **Environment overview is the Grafana home dashboard** of the bundled stack. The dashboards are checked statically (lint, metric inventory, structure tests, a Node port of the jsonnet library; a test only proves that the port reproduces the committed JSON, so the jsonnet golden check remains the authority). Every dashboard links to the others, shares the crosshair, defaults to the last 6 hours with a 30 second refresh, and shows the annotations "API started", "Container restarted", "Budget exceeded" and "Alert firing".

| Dashboard (uid) | Panels | Shows |
| --- | --- | --- |
| Environment overview (`lari-overview`, home) | 18 of 18 | One screen for "is it fine": API reachable, run failure ratio, model error ratio, API 5xx ratio and the cost of the last 24 hours; runs per minute by outcome, run duration p50 and p95, model call latency p95 by provider, API latency p95 and responses by class; the containers closest to their memory limit. Collapsed rows: the firing alerts (empty while the [alert rules](../operations/alerts.md) are off, which is the default), budget outcomes, CPU throttling, scrape targets that are down and dropped log events, and the age of the oldest pending approval or background action. Variables `environment`, `project`, `agent`, `provider`. |
| Agents and runs (`lari-agents`) | 24 of 24 | Runs started, success rate and failed runs; runs by outcome and run duration percentiles; duration, failure ratio and load by agent (the agent label is free text, so panels show the top 10 or 15 only); tool calls per minute by tool and by outcome (`ok`, `error`, `invalid_arguments`, `denied`, `rejected`, `limited`, `not_visible`) and the tool failure ratio; the oldest pending action, approval requests by outcome, approval wait p50 and p95 and background actions by state; context compactions by kind; CLI agent attempts; the slowest runs from Tempo. Variables `environment`, `agent`, `status`, `tool`, `interval`. |
| Models and cost (`lari-models`) | 20 of 20 | Cost, projected 30 days, tokens, cache hit ratio, unpriced calls and lost or parked usage ledger rows; cost per hour and tokens per minute by model; cost share and cost per 1,000 output tokens by model; latency, time to first token and error ratio by provider; generation cost by kind; budget outcomes; a model scorecard table. **Amounts are per currency and never added together**: one value or series per currency, six decimals. Variables `environment`, `provider`, `model`, `currency` (one at a time), `interval`. |
| Infrastructure (`lari-infra`) | 36 of 36 | Restarts, OOM kills, throttled containers and scrape targets down; CPU and memory against the container limit; throttling ratio, network and block I/O; restarts over time and container filesystem usage; Neo4j memory against its limit; Redis memory against `maxmemory`, bus shedding and failures, feed lag and pending (the Redis meter of the alert rules); Prometheus series and TSDB size; the log sink queue and the telemetry volume; the client side latency of MongoDB and PostgreSQL commands and the store errors per second; Qdrant requests per second, gRPC p95 and resident memory (the native `/metrics`, scraped by the job `qdrant`); MongoDB connections, WiredTiger cache and operations (only with the optional exporter, otherwise the panels say so); the PostgreSQL connection pool (the Npgsql meter). The panels Volumes above 85 percent, Pods not ready and Persistent volume usage read opt-in sources (the kubelet volume scrape and kube-state-metrics, chart only): while the source is off they show the short text "Kubernetes only" (the panel description names the switch), never a zero. Container panels need cAdvisor (Compose) or the kubelet scrape (chart). OOM kills exist only with the kubelet scrape: Compose starts cAdvisor with `oom_event` disabled and the panel reads "Kubernetes only". Variables `project`, `service`. |
| RAG and memory (`lari-rag`) | 37 of 37 | Ingestion success ratio, documents processing and failed, documents with an incomplete graph, entity extraction failures, ingestion duration, the recovery worker (recovered, retried, ended failed), search latency (p95 and p50 by mode), the share of searches with no result and entities kept per chunk (the Search latency p95 tile reads `No searches in range` instead of NaN while the range holds no search; the API latency tile does the same); a row for the stores (Qdrant collections and vectors, gRPC p95 and memory against the limit, from the Qdrant scrape, and the graph size); a row for memory (operations, search latency, failed previews and descriptions); and the embedding and extraction cost; and a collapsed row **Memory retrieval** (rerank outcomes, the ranking strategy that ran, searches that ran another strategy than the policy asked for, memory tier failures, searches with no result, memories returned per search, vector jobs waiting and the age of the oldest one, vector job attempts, why vector writes were queued, re-embedding runs active and ended, the automatic recall at run start and the size of the recalled-memory block); and a collapsed row **Retrieval and memory stages** (p95 time of each stage of a collection search and of a memory search). The raw tenant tag of the `rag.*` counters is always summed away. Variables `environment`, `project`, `interval`. |
| API and platform (`lari-api`) | 29 of 29 | 5xx ratio, latency without the streaming routes, rate-limited share, 401 and 403, SignalR connections; responses by class, latency and 5xx by route; collapsed rows for the rate limiter and authentication, live connections, the .NET runtime (CPU against the limit, memory and GC, thread pool, exceptions), outbound calls by server, provider 402 and 429 responses, the refused stored secrets, the login outcomes and the access cache. The route group is a single select (a route is matched case-insensitively with and without the leading slash). The runtime, Kestrel, SignalR, rate limiter and HTTP client series are built-in meters whose Prometheus names follow the OpenTelemetry conversion rules (the metric inventory marks them as derived). Variables `environment`, `project`, `route_group`, `interval`. |
| Logs and traces (`lari-logs`) | 21 | Error, warning and dropped log lines, distinct error templates, errors per minute by source and by error code, the top error and warning templates, the log lines for a tenant hash and an agent, every log line of one run, and the Tempo searches: the trace of one run, failed runs, slow model calls, provider errors by status and tool failures; the log pipeline (volume, queue and drops, scrape size) in a collapsed row. The log filters use the snake case field names of the sinks (`run_id`, `agent_name` or `agent`, `error_code`, `tenant_hash`, `session_id`, `user_hash`; see [Log field names](#log-field-names)). A successful run writes no log line: the trace is its record. The trace panels need Tempo and show the sampled runs only. Variables `environment`, `tenant_hash`, `run_id` (text boxes), `agent`. |
| Rightsizing (`lari-rightsizing`) | 17 of 17 | Per container, the average, p95 and peak of CPU and memory over a window (1 to 14 days) against the request and the limit, a table with headroom, request efficiency, the suggested requests and limits (the rule of `summarize-resources.mjs`: p95 plus 20 percent, peak plus 50 percent) and the action, throttling, OOM kills and restarts, the load beside the usage and the API CPU seconds per run. It reads recording rules (`lari-rightsizing.rules.yaml`, every minute). The request panels (over-provisioned containers, CPU and memory requested against p95 used), the capacity that can be freed and the autoscaler panels (requests against node allocatable, HPA current against desired replicas) need kube-state-metrics (`observability.stack.kubeStateMetrics.enabled`, opt-in): on Compose and on a chart without it the stat panels read "Kubernetes only" (the description names the switch) and the others show a no-data text that names it, and the rest of the dashboard shows limits and usage. Variables `project`, `service`, `window`. |

**Screenshots.** Each dashboard has an image in the [screenshot gallery](../frontend/screenshots.md#dashboards-in-grafana) (kiosk view, the last 30 minutes of the local stack, dark theme): [Environment overview](../frontend/screenshots.md#123-grafana-environment-overview), [Agents and runs](../frontend/screenshots.md#124-grafana-agents-and-runs), [Models and cost](../frontend/screenshots.md#125-grafana-models-and-cost), [RAG and memory](../frontend/screenshots.md#126-grafana-rag-and-memory), [API and platform](../frontend/screenshots.md#127-grafana-api-and-platform), [Infrastructure](../frontend/screenshots.md#128-grafana-infrastructure), [Logs and traces](../frontend/screenshots.md#129-grafana-logs-and-traces) and [Rightsizing](../frontend/screenshots.md#130-grafana-rightsizing); also the [data sources](../frontend/screenshots.md#131-grafana-data-sources), their [health](../frontend/screenshots.md#132-grafana-data-source-health) and [one Tempo trace](../frontend/screenshots.md#133-grafana-a-tempo-trace). `node scripts/screenshots/retake.mjs` takes them again.

The retired dashboards are gone with no fallback: `lari-resources` (replaced by Infrastructure), `lari-errors` and `lari-telemetry-quality` (their log panels are folded into Logs and traces; the Loki queries under [Reading error logs](#reading-error-logs) and `scripts/observability/loki-errors.mjs` still work outside Grafana). `lari-overview` keeps its uid and address. The provider has `disableDeletion: false` (Compose and chart), so Grafana **deletes** every dashboard that is no longer in the package: on a stack whose `grafana-data` volume already holds the old dashboards the three retired ones disappear at the next start. The same rule removes a dashboard that someone created by hand inside the provisioned folder "Lari": keep your own dashboards ("Save as") in another folder. A chart install without Grafana persistence (the default) starts clean.

**Panels that wait for a metric.** A panel whose metric or label does not exist is **not generated**: a panel that always says "No data" is not shown. Each dashboard definition declares what a panel needs, the metric inventory (`scripts/observability/dashboards/metrics.json`) says which of them exist, and a change that adds a metric to the host flips its inventory entry, which makes the panel appear. `node scripts/observability/dashboards/build.mjs --list-skipped` prints what is missing and why; with the current inventory it lists no skipped panel.

**Alerts.** The alert rules (`lari-alerts.yaml`, 26 rules today, generated from the same inventory so a rule never names a missing metric) are **off by default** and the bundled stack has no Alertmanager: `observability.alerts.enabled` in the chart, `LARI_ALERT_RULES_DIR` in Compose, rules, thresholds and runbooks in [Alert rules and runbooks](../operations/alerts.md). The recording rules that the Rightsizing dashboard reads are always loaded. Panels on an optional source that is configured but empty carry a "no data" text that names the switch (Tempo, the kubelet scrape).

**Series naming.** The Prometheus `environment` label comes from the scrape (`local` in Compose, `api.config.observability.environment` or `api.environment` in the chart); the resource attribute `deployment.environment` is not a label of the metrics. Prometheus keeps 15 days (the rightsizing view needs a window that long) and runs with exemplar storage, so a latency panel can open an example trace in Tempo; a log line with a `trace_id` opens its trace and a trace opens its log lines (Loki derived field and Tempo `tracesToLogsV2`).

Model calls, tokens and cost are metrics (`lari.model.*`, see [Model calls](#model-calls)); the usage ledger (`GET /api/admin/analytics/usage`) stays the source for billing and per-tenant, per-user and per-agent questions, which a metric label deliberately cannot answer, so no dashboard shows them.

**Datastore scrape sources.** Qdrant, the optional MongoDB exporter and the Npgsql meter feed the Qdrant, MongoDB and PostgreSQL panels of the Infrastructure and RAG and memory dashboards, which are in the committed dashboards. They are generated even when the source is off, and then say so in their "no data" text, because the committed JSON cannot know which install it runs on.

- **Qdrant (`/metrics` on 6333).** The chart's Prometheus has the job `qdrant` (`observability.stack.prometheus.qdrantScrape.enabled`, default true, only with the bundled Qdrant). Qdrant answers `/metrics` only with its API key, so Prometheus reads the key from a file (`http_headers` with `api-key` and `files`, Prometheus 3): the file is one item of the existing `<release>-qdrant-auth` Secret, mounted read-only, and no template reads or prints the value. The Qdrant NetworkPolicy admits Prometheus on 6333 only with the scrape, next to the API on 6334. Compose: Prometheus joins the internal `stores` network and scrapes `qdrant:6333` (that stack sets no Qdrant key).
- **MongoDB exporter (optional).** `mongod` has no Prometheus endpoint. `observability.exporters.mongodb.enabled=true` (chart, default false; needs the bundled MongoDB and Prometheus, the render fails otherwise) deploys the Percona `mongodb_exporter` (pinned tag, `--collector.diagnosticdata`) and the monitoring user `lari_monitor` (role `clusterMonitor`, key `monitor-password` of the MongoDB Secret), which the same init script creates only when `MONGO_MONITOR_PASSWORD` is set. The exporter connects over TLS with the CA only and the password reaches it as an environment variable from the Secret. Compose: `scripts/local-stack.sh --mongo-exporter` (with `--observability` and MongoDB) records `LARI_MONGO_EXPORTER=on` and a generated `MONGO_MONITOR_PASSWORD` in the state file and starts the profile `mongo-exporter`; `--no-mongo-exporter` stops it. The user is not removed when the exporter is turned off again.
- **PostgreSQL pool.** The Npgsql meter is registered in the host (see [Store latency](#store-latency)); there is nothing to switch on.

The checks are the source-level tests (`scripts/tests/helm-datastore-scrape.test.mjs`) and the render cases of `scripts/validate-l4ri-app.sh`.

**Opt-in scrape sources.** Three panels of Infrastructure and six of Rightsizing read a source that is off by default. They are in the committed JSON (the JSON cannot know which install it runs on), carry "Needs ..." in their description and, while the series is absent, show a no-data text that names the switch (the small stat tiles read "Kubernetes only" and name the switch in their description, because a long text does not fit a tile); the stat panels that count something guard their zero with a count of the source series, so "0 volumes above 85 percent" is never confused with "no volume statistics". `observability.stack.kubeStateMetrics.enabled` (chart) deploys kube-state-metrics (a ClusterRole that lists and watches pods, nodes and HorizontalPodAutoscalers) and the Prometheus job that scrapes it: the requests, node allocatable, HPA and pod readiness panels and the restart alert need it. With `kubeletScrape.enabled` Prometheus also scrapes the kubelet volume statistics (three `kubelet_volume_stats_*` series). Compose has no equivalent of either source. The two alerts that read these series are in the rule file and stay silent without the source.

| Panel | Needs | Switch (chart) | Compose |
| --- | --- | --- | --- |
| Infrastructure: Volumes above 85 percent, Persistent volume usage | kubelet volume statistics (`kubelet_volume_stats_*`, job `kubelet`) | `observability.stack.prometheus.kubeletScrape.enabled=true` | no equivalent: the panels say so |
| Infrastructure: Pods not ready | kube-state-metrics (`kube_pod_status_ready`) | `observability.stack.kubeStateMetrics.enabled=true` | no equivalent: the panel says so |
| Rightsizing: (over-provisioned containers, CPU and memory requested against p95 used, capacity that can be freed) | the request series, recorded as `lari:container_cpu_request_cores` and `lari:container_memory_request_bytes` from `kube_pod_container_resource_requests` | `observability.stack.kubeStateMetrics.enabled=true` | no equivalent: the panels say so |
| Rightsizing: Requests against node allocatable, HPA current against desired replicas | kube-state-metrics (`kube_node_status_allocatable`, `kube_horizontalpodautoscaler_*`) | `observability.stack.kubeStateMetrics.enabled=true` | no equivalent: the panels say so |
| Alerts `LariContainerRestarting` | kube-state-metrics (`kube_pod_container_status_restarts_total`) | `observability.stack.kubeStateMetrics.enabled=true` and `observability.alerts.enabled=true` | silent |
| Alerts `LariVolumeNearlyFull` | kubelet volume statistics | `kubeletScrape.enabled=true` and `observability.alerts.enabled=true` | silent |

### Changing a dashboard

Edit the definition in `scripts/observability/dashboards/src/*.data.libsonnet` (data only: panels, queries, units, thresholds, what each needs) or the shared library in `lib/lari.libsonnet`, then regenerate and check:

~~~bash
node scripts/observability/dashboards/fetch-tools.mjs --record-checksums   # first time only: records the sha256 of the pinned downloads in tools.json (review and commit)
node scripts/observability/dashboards/fetch-tools.mjs          # the pinned jsonnet and jsonnet-bundler into .tools/, checked against tools.json
node scripts/observability/dashboards/build.mjs --write        # regenerate the committed JSON
node scripts/observability/dashboards/build.mjs --check        # the golden check: the committed JSON equals a fresh build
node scripts/observability/dashboards/lint.mjs                 # layout, units, palette, privacy and query rules
node scripts/observability/dashboards/check-metrics.mjs        # every metric and label of every query is in the inventory and the inventory matches the code
node --test scripts/tests/dashboards*.test.mjs
~~~

`validate-dashboards.mjs --url http://127.0.0.1:9090` runs every Prometheus query of the shipped dashboards against a Prometheus and exits 1 when one fails (`--require-data` also lists the panels that have no data yet). `check-metrics.mjs --url <prometheus>` lists the series that are derived from the exporter rules but not seen on a live scrape yet.

Without jsonnet, `node scripts/observability/dashboards/fallback-render.mjs` regenerates the committed JSON from the same definitions. It is a Node port of the library, kept only as a labelled fallback (the jsonnet build is the authority and a test fails when the two drift).

### Reading error logs

The Loki query is `{service_name="lari-api"} | json | level=~"Error|Fatal|error|fatal"`. The sink writes one JSON object per line with `message`, `template`, an `exception` (type, message, stack trace) and the event properties (`run_id`, `agent_name`, `tenant_id`, ...); `level`, `service_name` and `deployment_environment` are the index labels, and `trace_id`, `tenant_id`, `correlation_id` and `source_context` are structured metadata. To group failures, count by the stable `template`: `topk(15, sum by (template) (count_over_time({service_name="lari-api", level=~"Error|Fatal|error|fatal"} | json [1h])))`, so one failure that mentions many ids is one row. A rising "Log events dropped" panel (Environment overview, collapsed row "Infrastructure at a glance") means errors may be missing from Loki. To follow one failure, copy its `RunId` or `trace_id` into a Loki query (`{service_name="lari-api"} | json | RunId="..."`) or into Tempo. For a report outside Grafana use `scripts/observability/loki-errors.mjs`.

## Monitor resources and size the cluster

During the tests sample the containers, then ask for a recommendation:

~~~bash
scripts/observability/monitor-resources.sh --project lariaiapi --interval 10 --output resources.csv     # compose
scripts/observability/monitor-resources.sh --kubectl --namespace lari --interval 15 --output resources.csv   # cluster
node scripts/observability/summarize-resources.mjs resources.csv
~~~

The summary prints p50, p95 and maximum CPU and memory per container, requests (p95 plus 20 percent) and limits (maximum plus 50 percent), notes for Neo4j (heap and page cache sit inside the limit), MongoDB (the WiredTiger cache is part of the working set), Qdrant (memory grows with the indexed vectors) and Redis (`maxmemory`), and a `values.yaml` snippet for `helm/l4ri-app`. The chart defaults are initial values, "to be tuned from measurements"; `values-examples/small.yaml` is a smaller profile for single-node clusters. The Infrastructure dashboard shows the same series over time, and `loki-errors.mjs` shows what failed while the load ran. See the [tools README](../../scripts/observability/README.md).

## Telemetry quality

The scripts `scripts/observability/audit-logs.mjs` and `audit-traces.mjs` audit the logs, traces and metrics (levels, duplicates, correlation, redaction, cardinality, spans, histogram buckets, overhead) and repeat the checks against any stack; `audit-traces.mjs` also checks the model-call spans (required attributes, token usage on successful calls, a run span as parent, a hashed tenant, no content unless capture is on).

## Related guides

- [API reference](../api/index.md)
- [Event streaming](../streaming/index.md)
- SLO thresholds, collectors and alert rules are deployment-owned. Each host
  defines them for its own topology and traffic.
- [Observability contract and live tests](contract-tests.md)
- [Log sink load and back-pressure tests](load-tests.md)
- [Observability tools](../../scripts/observability/README.md): resource sampling and sizing, error reports and the log and trace audits
