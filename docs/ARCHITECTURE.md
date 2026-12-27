# Lari.AI framework architecture

## Scope

This repository owns reusable .NET framework packages and reference samples. An adopting application owns its API routes, authentication policy, administration screens, and deployment decisions. `Lari.AI.Extensions.Web` provides optional host composition helpers; it is not an application API.

## What is in this repository and what is not

| In this repository (open source, AGPL-3.0-or-later) | Outside this repository |
| --- | --- |
| The 63 framework library projects listed in the [package inventory](packages/index.md): Core, Runtime, providers (including the MuseTalk adapter), persistence, vector and graph, object storage, channels, distribution, streaming, documents and OCR, observability. | Product APIs, product workflows and product-specific screens. They belong to consuming applications. |
| `Lari.AI.Extensions.Web`: opt-in generic ASP.NET Core controllers, SignalR run hub and health probes. | Authentication policy, role and tenant mapping, OAuth credentials, secret encryption keys and rate-limit values. The host supplies them. |
| `Lari.AI.Api`: the community reference API host, and the community reference web host with the shared `@lari/web` frontend package ([Frontend](frontend/index.md)). | Commercial add-on products and any module that is not published here. They are separate offerings with their own documentation. |
| The example projects (`Lari.Samples.*`: offline-runnable examples built on the shared `Lari.Samples.Common` project, plus the distributed control-plane samples; see [Examples](examples/index.md)), container files (the API and web images run as a non-root user) and the Helm chart for the community hosts. | Production infrastructure: databases, collectors, dashboards, alert rules, secrets and retention. |

Everything documented under `docs/` describes the left-hand column. The license and the commercial license option are in the [licensing guide](licensing.md). A feature that is described here but needs a service you must run yourself (MongoDB, PostgreSQL, Redis, Qdrant, Neo4j, Kafka, Loki and the rest of the Grafana stack, a provider account) is still part of the framework; the service and its operation are not part of the packages.

## Dependency model

```mermaid
flowchart BT
    CORE["Lari.AI.Core<br/>domain contracts and stable ports"]
    RUNTIME["Lari.AI.Runtime<br/>orchestration and in-process services"]
    WEB["Lari.AI.Extensions.Web<br/>ASP.NET Core composition"]
    ADAPTERS["Provider, persistence, storage,<br/>channel and social adapters"]
    DIST["Lari.AI.Distribution<br/>control-plane and worker contracts"]
    GRPC["Distribution gRPC transport"]
    SAMPLES["Samples and consumers"]

    RUNTIME --> CORE
    WEB --> RUNTIME
    WEB --> CORE
    ADAPTERS --> CORE
    DIST --> CORE
    GRPC --> DIST
    GRPC --> CORE
    SAMPLES --> WEB
    SAMPLES --> RUNTIME
    SAMPLES --> ADAPTERS
    SAMPLES --> DIST
```

The observability packages are not in the diagram: they reference no Lari.AI project outside their own family.

## Dependency rules

1. Core defines contracts and policies without references to other Lari.AI projects, infrastructure SDKs, or ASP.NET Core.
2. Runtime implements Core ports and does not reference provider or persistence adapters.
3. Technology adapters depend on the contracts they implement and their own external SDKs. An adapter must not depend on Runtime to reach a service.
4. `Lari.AI.Extensions.Web` is an optional composition layer over Core, Runtime and Storage. It provides opt-in generic MVC controllers and SignalR mapping for identity/bootstrap/MFA, general admin, tenant/module administration, catalogs, tenant-scoped secrets, managed API Tools/MCP administration, external Google/GitHub sign-in, RAG, budgets, usage analytics, embedding price overrides, memory policies, tool and CLI approvals and agent execution. It exposes no generation (image, video, speech, voice) route; those contracts are in [Core: Generation](core/generation.md) and are called by the host. The consuming host supplies bearer/session policy, role/tenant mapping, OAuth credentials and callback origins, secret encryption keys, rate-limit values, durable stores, product APIs and frontend composition.
5. Distribution packages define remote execution contracts and transport. A worker receives only the configuration and capabilities needed for its work; it does not receive the control plane's system-of-record credentials.
6. Persistence adapters do not reference `Lari.AI.Storage`; Storage is for files, and tenant storage preferences are a Core port.
7. Samples demonstrate composition and remain outside the runtime package graph.

## Project groups

| Group | Projects |
| --- | --- |
| Core and runtime | `Lari.AI.Core`, `Lari.AI.Runtime` |
| Hosting helpers | `Lari.AI.Extensions.Web`, `Lari.AI.Hosting`, `Lari.AI.Hosting.Status` |
| Channels | `Lari.AI.Channels` and Alexa, Email, gRPC, Telegram and WhatsApp adapters |
| Smart home | `Lari.AI.Integrations.HomeAssistant` |
| Social | `Lari.AI.Social` and LinkedIn, Meta, Threads, TikTok, X and YouTube adapters |
| Distribution | `Lari.AI.Distribution`, `.Grpc`, `.Memory` and `.Retrieval` |
| Providers | Amazon, Anthropic, ComfyUI, ElevenLabs, fal, Google (Vertex AI), Google Gemini (Gemini API key: chat, embeddings, image, video), HeyGen, LocalEcho (offline), MuseTalk, OpenAI, OpenRouter, Pollinations, Runway, VoiceStudio and ZAI; LocalSpeech (speech on your own voice service); guardrail models TypeSafe (Jev) and LocalGuard (local classifier) |
| Persistence | MongoDB, MongoDB.Rag, MongoDB.Integrations, PostgreSQL (full Core set); Redis coordination (`Lari.AI.Distribution.Redis`) |
| Storage and search | `Lari.AI.Storage` and the Local, S3, Azure Blob and GCS adapters; VectorStorage InMemory/Qdrant; Graph Neo4j |
| Documents and images | `Lari.AI.Documents`, `Lari.AI.Ocr.Tesseract` and `Lari.AI.Imaging.Magick` |
| Analytics export | `Lari.AI.Analytics.Parquet` |
| Streaming and observability | Streaming/Kafka, logging (Loki and OTLP sinks, optional Elasticsearch), `Observability.Hosting` defaults and OpenTelemetry |
| Samples | `Lari.Samples.Common` and the example projects listed in [Examples](examples/index.md) (console agent, control-plane host, distributed client, memory and retrieval workers, and the offline examples for cost governance, governed tools, agent team, social publisher, WhatsApp bot, event streaming, CLI workspace, resilient runs, observability and others) |

`Lari.slnx` is the source-build entry point. Test projects are included with each module; integration suites that need external services are identified in their project names and test configuration.

## Observability boundary

`Lari.AI.Observability.Hosting` wires one call (`ConfigureLariObservability`) over three lower-level packages: Logging (Serilog, redaction, correlation), the log sinks (OTLP and Loki; the Elasticsearch sink is a separate opt-in package that the host adds itself) and OpenTelemetry (traces and metrics). The reference signal path is Grafana LGTM: logs go to Loki (OTLP through Alloy preferred, direct Loki sink as the fallback), traces to Tempo and metrics through a host-mapped Prometheus scrape endpoint by default or optional OTLP push. Elasticsearch is opt-in only. With redaction enabled (the default), Lari.AI logger helpers redact before the console and sinks configured through them; standalone sink composition must add its own redaction stage. The packages emit telemetry; the collector, backends, dashboards, alert rules and retention belong to the deployment. See [Observability](observability/index.md).

## Channel boundary

`Lari.AI.Channels` defines provider-neutral message, conversation, pricing and handoff contracts. A channel adapter (`Lari.AI.Channels.Alexa`, `.Email`, `.Grpc`, `.Telegram`, `.WhatsApp`) references only `Lari.AI.Core`, `Lari.AI.Channels` and `Lari.AI.Storage`. Each external integration is independently registered. The channel packages do not own the application API or the screen that configures them. See [Channels](channels/index.md) for behavior and options.

## Social boundary

`Lari.AI.Social` defines the publishing contracts (publishable content, publishing adapters, status, account resolution, platform metadata and validators); it references only `Lari.AI.Core`. A social adapter (`Lari.AI.Social.Meta`, `.Threads`, `.TikTok`, `.YouTube`, `.LinkedIn`, `.X`) references only `Lari.AI.Core`, `Lari.AI.Social` and `Lari.AI.Storage`. No Social project references a Channels project, and no Channels project references a Social project, as a project reference, a package reference or a `using`; `Lari.AI.Runtime` references neither family. The helpers both families need (the bounded outbound HTTP helper `OutboundHttp` and `StableIdempotencyKey`) are owned by `Lari.AI.Core` (`Lari.AI.Core.Shared`). A host may reference both families; that is composition, not a dependency between them. The `ChannelSocialBoundaryTests` and `ProjectDependencyTests` in `Lari/Lari.AI.Architecture.Tests` enforce these rules, including that no public Social type has `Channel` in its name and that the Social account key is read only through `PlatformMetadataReader`. See [Social](social/index.md) and [Channels versus Social](social/channels-versus-social.md).

WhatsApp is the most stateful adapter: its webhook surface validates the request signature and payload size, records an idempotent inbox event, and acknowledges receipt before a background worker performs normalization or agent execution. An outbox handles retries for outbound messages. Hosts choose the durable stores and secret source.

## Distributed execution boundary

The control plane owns tenant policy and target configuration. A worker serves one capability and calls back through the read-only control-plane query contract when required. The control plane dispatches work over Distribution gRPC using a target token and a signed tenant claim; optional mTLS authenticates the transport. See [Distributed execution](distribution/index.md) and its [reference samples](examples/distributed.md).

## CLI agent execution boundary

An agent whose `executionKind` is `claude-code`, `codex` or `opencode` is executed by an external CLI instead of the Lari model loop. The feature is part of `Lari.AI.Runtime` and is disabled by default. Runtime owns the run, budget, usage and event lifecycle; the CLI owns its own model loop inside a private, throw-away directory, and can reach Lari only through a loopback MCP bridge that re-applies tool authorization on every call. Durable state (approvals and external sessions) sits behind Core ports, so Runtime depends on no database.

```mermaid
flowchart LR
    RUN["Runtime<br/>run lifecycle, budget, usage"] --> BACKEND["CLI execution backend"]
    BACKEND --> SUP["Process supervisor<br/>private workspace, minimal env"]
    SUP --> CLI["Claude Code / Codex / OpenCode"]
    CLI -- "MCP, bearer token, 127.0.0.1" --> BRIDGE["Tool bridge"]
    BRIDGE --> GATE["Tool gateway<br/>authorization, limits"]
    BRIDGE --> WS["Typed workspace operations"]
    WS -- "effects need approval" --> APPR["ICliApprovalStore (Core port)"]
    BACKEND -- "resume lease" --> SESS["ICliSessionStore (Core port)"]
    APPR --> STORES["Memory, MongoDB or PostgreSQL adapter"]
    SESS --> STORES
```

See the [CLI agents guide](runtime/cli-agents.md) for configuration, isolation, budgets and the optional extensions.

## Package and release model

Modules build from project references in this repository. `scripts/pack-framework.ps1` produces an isolated set of packages with a caller-supplied version for package-boundary validation. The pack scripts require a clean Git worktree, stamp the source commit into each NuGet repository field, and verify package ID/version/commit plus SHA-256 before reporting success. The feed configuration is local and temporary. Packages are not published yet; releases are prepared by the maintainers, and the validation packages are not release artifacts.

## Folder convention

Core and Runtime group types by capability. Adapter projects use technology-oriented project names and keep vendor-specific request mapping, options, and service registration inside that adapter. Test projects sit beside the project they exercise so their dependencies and external-service requirements are visible.
