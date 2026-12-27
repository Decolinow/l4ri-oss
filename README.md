<div align="center">
  <img src="docs/assets/lari-banner.svg" width="760" alt="LARI — Lifecycle for Agent Reasoning & Interaction" />

  <p><strong>Build and compose AI agent systems with .NET.</strong></p>
  <p>Agent runtime · Governed tools · Retrieval · Providers · Channels · Distributed modules</p>

  <p>
    <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0--or--later-7c6bf2.svg" alt="GNU AGPL 3.0 or later; a commercial license is available separately" /></a>
    <img src="https://img.shields.io/badge/.NET-10-512BD4.svg" alt=".NET 10" />
    <img src="https://img.shields.io/badge/status-beta-21b8c7.svg" alt="Beta" />
  </p>
</div>

---

LARI (**Lifecycle for Agent Reasoning & Interaction**) is a modular framework for building AI agents as application components. It builds on `Microsoft.Extensions.AI` with execution lifecycle management, governed tools, retrieval-augmented generation, tenancy contracts, persistence adapters, event streaming, and observability.

This repository contains reusable framework packages, the community API host, the community reference web host, and samples. Product APIs, workflows, and screens are outside this distribution. The web host composes only the generic modules from [`@lari/web`](frontend/README.md).

## Status

Version `0.1.0-beta-03` is the third public beta; the first one was `0.1.0-beta-01`. It covers 62 .NET packages, `@lari/web` and both Helm charts. Build the packages from source or from a [local feed](docs/local-package-feed.md). See the [changelog](CHANGELOG.md), the [upgrade notes](docs/upgrading.md) and the [security reporting policy](SECURITY.md).

This is pre-1.0 software. APIs, package support, persistence coverage, and deployment guidance can change between beta releases. In particular, the provider, channel, social and CLI-agent adapters are covered by fakes, fixtures and scripted endpoints; opt-in live suites check them against the real services with your own credentials.

## What is in the box

Lari.AI gives a .NET application the parts an agent system needs beyond a model call: a governed run loop, tools with risk levels and approvals, retrieval and memory, provider and channel adapters, durable stores, tenancy, observability and a deployable host. Every part is a separate package behind a Core contract, so an application takes the layers it needs and replaces the rest.

- **Build on contracts.** `Lari.AI.Core` holds provider-neutral contracts and references no database, HTTP client or vendor SDK. `Lari.AI.Runtime` implements them in process.
- **Run anywhere the contracts reach.** In-memory stores for development and tests; MongoDB and PostgreSQL for durable state, Redis for locks, events and cache; Qdrant and Neo4j for vectors and graphs; four object-storage backends.
- **Govern what agents do.** Tool risk levels, human approvals, hooks, token and cost budgets, endpoint policy, log redaction and replay protection are part of the framework, not add-ons.
- **Long input stays out of the context.** A chat message over 12,000 characters is saved as a file; an agent that can read files receives a preview and the path to read in pieces (one that cannot gets the text in the request, within a share of the context), so there is no small message cap ([long input as a file](docs/runtime/long-chat-input.md)).
- **Try it without an account.** Twenty offline example applications run with no key and no network, and the community API and its React admin console start with in-memory stores (the Docker Compose install keeps its state in MongoDB).

### Architecture overview

```mermaid
flowchart TB
    subgraph Apps["Applications"]
        API["Community API<br/>Lari.AI.Api"]
        ADMIN["Admin UI and chat shell<br/>@lari/web"]
        SAMPLES["Example projects<br/>Lari.Samples.*"]
    end
    WEB["Web / API layer<br/>Lari.AI.Extensions.Web<br/>controllers, SignalR run hub"]
    subgraph Engine["Runtime"]
        RT["Run loop, delegation, tools, hooks,<br/>approvals, budgets, skills, prompts,<br/>retrieval and memory services"]
        CLI["CLI agents<br/>Claude Code, Codex, OpenCode"]
    end
    CORE["Core contracts and policies<br/>Lari.AI.Core"]
    subgraph Adapters["Adapters behind Core ports"]
        PROV["Providers<br/>chat, embeddings, image,<br/>speech, video, avatar"]
        CHAN["Channels<br/>WhatsApp, Email, gRPC"]
        SOC["Social<br/>Meta, Threads, TikTok,<br/>YouTube, LinkedIn, X"]
        PERS["Persistence and coordination<br/>MongoDB, PostgreSQL, Redis (locks),<br/>Qdrant, Neo4j"]
        STOR["Storage<br/>Local, S3, GCS, Azure Blob"]
        OBS["Observability and streaming<br/>OpenTelemetry, Prometheus,<br/>Loki, Kafka"]
        DIST["Distribution<br/>control plane and workers"]
        DOCS["Documents and OCR<br/>parsers, chunkers, Tesseract"]
    end
    ADMIN -->|HTTP and SignalR| API
    API --> WEB
    SAMPLES --> RT
    WEB --> RT
    RT --- CLI
    RT --> CORE
    Adapters --> CORE
    API -. registers .-> Adapters
```

Core remains independent of hosting, provider SDKs and persistence implementations, and architecture tests enforce the dependency direction. Social (publishing to public networks) and Channels (conversations with people) are separate package families. See [architecture and dependency rules](docs/ARCHITECTURE.md).

### Capabilities at a glance

The [package inventory](docs/packages/index.md) names every package; the last column of each table links to the guide for that area.

#### Agents and runtime

| Capability | What you get | Guide |
| --- | --- | --- |
| Native run loop | A streaming agent loop with tool calls, timeouts, cancellation, checkpoints, stale-run recovery and a run lease that fences superseded workers | [Execution loop](docs/runtime/execution-loop.md) |
| Delegation and orchestration | A built-in orchestrator and child runs with depth and child limits, refusal of self and cyclic delegation, and access filtering | [DefaultAgent orchestration](docs/runtime/default-agent-orchestration.md) |
| Skills and prompt catalog | A tenant skill catalog with progressive disclosure and `SKILL.md` import and export; reusable prompts with nested expansion | [Skills](docs/skills/index.md), [prompts](docs/prompts/index.md) |
| Hooks and placeholders | Event hooks with a condition grammar, configured per agent through the admin API; placeholder substitution with trust rules | [Hooks](docs/runtime/hooks-and-placeholders.md), [placeholders](docs/placeholders/index.md) |
| Approvals and risk | Tool risk levels (read-only, write, destructive, privileged), durable approvals, requester kept apart from approver | [Tools, hooks and placeholders](docs/core/tools-hooks-placeholders.md) |
| Background tools | A tool declared `Background` returns an action id at once and does not pause the run: a person approves it in the Approvals screen, a hosted executor claims it with a lease so that no two replicas run it, revalidating tenant, user permissions and risk, and the model reads the result later with `get_background_action` (at-most-once by default; the result is never pushed into the run) | [Background tools](docs/runtime/background-tools.md) |
| Budgets and pricing | Token and cost budgets that alert or refuse, a usage ledger, usage analytics including cache tokens, and model prices from an override, the provider's own table or a bundled public price catalog (dated, with its sources, and flagged when stale) | [Budgets](docs/core/budgets-memory-identity.md), [billing](docs/core/billing-and-pricing.md#bundled-price-catalog) |
| MCP and managed tools | An MCP client over `stdio`, Streamable HTTP (`http`) and HTTP with SSE (`sse`); remote servers are refused unless the operator lists their host; per-tenant managed API tools and MCP servers with review and enablement | [MCP servers](docs/runtime/mcp-servers.md), [Built-in tools](docs/runtime/built-in-tools.md), [administration](docs/administration/index.md) |
| CLI agents | Claude Code, Codex and OpenCode as agents (opt-in, off by default): tool bridge, workspace tools, durable approvals with pause and resume, a metering gateway that caps tokens and USD (the allowance is held in the shared budget store) | [CLI agents](docs/runtime/cli-agents.md) |
| Structured output | `ResponseSchema` on an agent makes the model answer with JSON that matches a schema, using each provider's own mechanism | [Providers](docs/providers/index.md#structured-output-by-provider) |
| Evaluation | Contracts, graders, a per-tenant job runner with cost and time limits, comparison of runs and a quality dashboard; the host supplies the cases | [Evaluation engine](docs/runtime/evaluation.md) |

#### Models and providers

The provider packages are named `Lari.AI.Providers.<Name>`: the 16 below, `LocalEcho` (an offline provider that needs no key) and the two guardrail models `TypeSafe` and `LocalGuard` ([guardrails](docs/security/guardrails.md)).

| Capability | Providers | Guide |
| --- | --- | --- |
| Chat and embeddings | `OpenRouter`, `ZAI`, `Google` (Vertex AI), `GoogleGemini` (Gemini API key, e.g. AI Studio credits), `Amazon` (Bedrock), `Pollinations`; chat only: `Anthropic` | [Providers](docs/providers/index.md), [Gemini](docs/providers/gemini.md) |
| Image | `Google` (Imagen), `GoogleGemini`, `OpenAI`, `Pollinations`, `ComfyUi` (local, with a persona LoRA adapter) | [Providers](docs/providers/index.md), [ComfyUI](docs/providers/comfyui.md) |
| Speech and voice | `ElevenLabs` (speech, voice design), `OpenAI`, `Pollinations`, `VoiceStudio` (local synthesis and voice cloning), `LocalSpeech` (local speech-to-text and text-to-speech) | [ElevenLabs](docs/providers/elevenlabs.md), [VoiceStudio](docs/providers/voicestudio.md) |
| Video | `Google` (Veo), `GoogleGemini`, `Runway`, `Fal`, `Pollinations` | [Gemini](docs/providers/gemini.md), [fal](docs/providers/fal.md) |
| Talking avatar | `HeyGen`, `MuseTalk` (local) | [HeyGen](docs/providers/heygen.md), [MuseTalk](docs/providers/musetalk.md) |

Chat and embedding adapters implement `Microsoft.Extensions.AI`; media adapters implement the Lari.AI generation contracts, including restartable asynchronous jobs. Image, speech, video and avatar clients resolved through the tenant-aware providers are costed automatically (an administrator's price override first, then the catalog) and recorded to the usage ledger, so generation shows in usage analytics and cost budgets ([Billing and pricing](docs/core/billing-and-pricing.md#automatic-recording-of-generation-calls)).

#### Retrieval and memory

| Capability | What you get | Guide |
| --- | --- | --- |
| RAG | Collections and documents, an upload preview, `search_knowledge_base` and `search_document` tools with an optional relevance floor (`MinScore`) | [RAG](docs/rag/index.md) |
| Hybrid search | Vector and keyword search merged by reciprocal rank fusion, weighted scores or opt-in graph/vector fusion, with optional reranking by a heuristic or a chat model | [Vector and graph storage](docs/persistence/vector-and-graph-storage.md), [RAG: hybrid search and fusion](docs/rag/index.md#hybrid-search-and-fusion) |
| Document parsing and OCR | PDF, Word, Excel, PowerPoint and text parsing that keeps page and section locations on chunks; Tesseract OCR for images, with an optional vision-model fallback | [Documents](docs/documents/index.md) |
| Chunking | Markdown-aware and semantic-similarity chunkers | [Documents](docs/documents/index.md) |
| Memory | Full-text, vector and graph memory tiers with policies and ranking (`save_memory`, `search_memory`) | [Budgets, memory and identity](docs/core/budgets-memory-identity.md) |

#### Channels and social networks

| Capability | What you get | Guide |
| --- | --- | --- |
| HTTP and SignalR | The host API and the run hub for chat, runs and live event streams (`Lari.AI.Extensions.Web`) | [Host API](docs/web/host-api.md) |
| gRPC | Agent execution and endpoint discovery over gRPC | [gRPC](docs/channels/grpc.md) |
| WhatsApp | Cloud API webhooks with signature checks, inbox, debounce, outbound messages, the 24-hour window, delivery statuses and a host policy for the Graph API address | [WhatsApp](docs/channels/whatsapp.md) |
| Email | Governed outbound email through SendGrid | [Email](docs/channels/email.md) |
| Outbound webhooks | Signed notices of run and approval events to an https address of the tenant, with retries, a delivery log and manual resend | [API: webhooks](docs/api/index.md#admin--webhooks-apiadminwebhooks) |
| Social publishing | Facebook Page and Instagram (Meta), Threads, TikTok, YouTube, LinkedIn and X behind one publishing contract, with idempotency keys, scheduling, status polling and stable error kinds with `RetryAfter` | [Social](docs/social/index.md), [Channels versus Social](docs/social/channels-versus-social.md) |

#### Persistence and storage

| Backend | What it holds | Guide |
| --- | --- | --- |
| In memory | Every store and a vector store, for development and tests; state is lost on restart | [Persistence](docs/persistence/index.md) |
| MongoDB | Agents, runs, conversations, identity, settings, budgets, secrets, catalogs, usage, full-text memory, the RAG catalog and the durable policy stores; the default persistence of the community Compose install | [Persistence](docs/persistence/index.md) |
| PostgreSQL | The Core stores, full-text memory and the durable policy stores | [Persistence](docs/persistence/index.md) |
| Redis | Coordination only: run cancellation and idempotency, event delivery, distributed locks and the shared claim replay store (never persistence) | [Persistence](docs/persistence/index.md) |
| Qdrant and Neo4j | Vectors for retrieval and memory; graph retrieval and graph memory | [Vector and graph storage](docs/persistence/vector-and-graph-storage.md) |
| Object storage | Local disk, Amazon S3, Google Cloud Storage and Azure Blob behind one file contract; eight named storage usages (four can be moved to another provider per tenant, four stay on local disk by design) | [Storage](docs/storage/index.md), [usages](docs/storage/contracts-and-resolution.md#storage-usages-what-writes-where) |

#### Multi-tenancy, modules and administration

| Capability | What you get | Guide |
| --- | --- | --- |
| Tenancy | Tenant-scoped data and policy, identity with roles and permissions, external OAuth sign-in | [Administration](docs/administration/index.md) |
| Modules | Every adapter is a module; an administrator enables it per tenant and sets its parameters, and host-pinned values are read-only. Parameters are typed (switch, number with range and unit, select, URL, list, secret), chat model ids come from the provider's model list (media modules have a fixed select or free text), and the Configure dialog renders from that metadata | [Modules](docs/modules/index.md#parameter-types-and-the-configure-dialog) |
| Administration | An admin API and a React console for tenants, agents, agent runs and an approvals inbox (pending tool calls and decisions, decided with the same effect as in the chat), budgets, one Pricing screen in Platform setup (tabs Model prices, Overrides and How prices are resolved: the price in force for every model and its source, and host-wide price overrides of any model kind with a note and a cost preview), RAG, memory (policies and a User memories tab to review and delete what agents remember), a read-only graph explorer (the Graph tab of RAG) while a graph storage module is enabled, skills, integrations, placeholders, secrets, storage, analytics and a security audit trail; light and dark themes, and a tenant switcher in the sidebar on a multi-tenant host (a single-tenant host shows none) | [Administration](docs/administration/index.md), [admin screens](docs/frontend/administration.md) |
| Distribution | A control plane and module workers over gRPC, with remote Retrieval and Memory handlers | [Distribution](docs/distribution/index.md) |

#### Security

| Capability | What you get | Guide |
| --- | --- | --- |
| Endpoint policy | An outbound HTTP policy that refuses loopback, private and link-local targets at connect time, and operator host lists for providers, remote MCP servers and the WhatsApp Graph API, all in one table with their defaults | [Operator policy settings](docs/security/index.md#operator-policy-settings), [Security and diagnostics](docs/runtime/security-and-diagnostics.md) |
| Redaction | Logs pass through a redaction stage by default (e-mail, tax ids, phone numbers, authorization headers, keys and tokens) | [Observability](docs/observability/index.md) |
| Guardrails | Layered checks of model input, output, tool calls and retrieved content, off by default, with an observe or enforce mode | [Guardrails](docs/security/guardrails.md) |
| Replay protection | Signed, target-bound tenant claims accepted once, with a shared replay store across replicas | [Distribution](docs/distribution/index.md) |
| Secrets and limits | Tenant secrets encrypted with `LARI_ENCRYPTION_KEY` (no default) and write-only after creation; API tool and MCP server credentials stored as references to a secret, with older definitions migrated automatically; a zip guard on uploads; login lockout | [Security guide](docs/security/index.md#secret-references-for-api-tools-and-mcp-servers) |

#### Observability and streaming

| Capability | What you get | Guide |
| --- | --- | --- |
| OpenTelemetry | One span tree per run with tool calls and delegations nested, metrics such as `lari.budget.outcomes`, and correlation ids | [Observability](docs/observability/index.md) |
| Prometheus | An opt-in scrape endpoint in the community API, or OTLP metrics | [Observability](docs/observability/index.md) |
| Logs | Structured logging with Loki (OTLP or direct), OTLP and Elasticsearch sinks | [Observability](docs/observability/index.md) |
| Event streaming | Run events routed to sinks, including an idempotent Kafka producer, and a durable history | [Streaming](docs/streaming/index.md) |
| SignalR | Live run events with replay from a sequence number | [Host API](docs/web/host-api.md) |

#### Deployment

| Capability | What you get | Guide |
| --- | --- | --- |
| Containers | API and web images that run as a non-root user, with Docker Compose profiles | [API README](Lari/Lari.AI.Api/README.md), [frontend hosting](docs/frontend/hosting.md) |
| Helm | `l4ri-app` for the API and web host (with a bundled MongoDB, Qdrant, Neo4j and Redis), `l4ri-infra` for optional MongoDB, Redis, Qdrant, Kafka, Neo4j and S3-compatible storage | [l4ri-app](helm/l4ri-app/README.md), [l4ri-infra](helm/l4ri-infra/README.md) |

### Try it without any key

Twenty example applications run offline: scripted models, deterministic embeddings and loopback fakes stand in for providers, so no key, network or container is needed. After `dotnet build Lari.slnx`, run any of these from the repository root:

```bash
dotnet run --project Lari/Lari.Samples.SupportAgent           # retrieval and memory tools answering from help articles
dotnet run --project Lari/Lari.Samples.DocumentQa             # Word, PDF, workbook and image Q&A with verified citations
dotnet run --project Lari/Lari.Samples.GovernedTools          # tool risk, approvals, hooks and a token budget
dotnet run --project Lari/Lari.Samples.WhatsAppBot            # signed webhooks, debounce and handoff against a fake Graph API
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase  # spans, metrics and redacted logs of one run
```

Each example has a guide with its expected output. Real mode is off unless you set `LARI_SAMPLE_MODE=real`, and no example reads a key from a file.

| Example | What it shows |
| --- | --- |
| [Support agent](docs/examples/support-agent.md) | `search_knowledge_base`, `search_document`, `save_memory`, `search_memory` |
| [Document Q&A](docs/examples/document-qa.md) | Parsing, OCR, two-stage retrieval and a citation checker |
| [Retrieval lab](docs/examples/retrieval-lab.md) | Vector, keyword, weighted and graph retrieval scored with recall, MRR and nDCG |
| [LGPD scan](docs/examples/lgpd-scan.md) | Personal-data screening with a typed-tool agent and a report |
| [Agent team](docs/examples/agent-team.md) | Orchestrator, specialists, the delegation tree and refusals |
| [Governed tools](docs/examples/governed-tools.md) | Risk, approvals, hooks, MCP and a managed API tool |
| [CLI workspace](docs/examples/cli-workspace.md) | A CLI agent with approvals, pause and resume and the metering gateway |
| [Resilient runs](docs/examples/resilient-runs.md) | Run lease, cross-node cancellation, recovery and fault injection |
| [Cost governance](docs/examples/cost-governance.md) | Pricing, ledger, analytics, budgets and a price what-if |
| [Multi-tenant host](docs/examples/multi-tenant-host.md) | Two tenants, modules, secrets, run ownership and rate limits |
| [Event streaming](docs/examples/event-streaming.md) | Sinks, the Kafka producer and SignalR replay |
| [Observability showcase](docs/examples/observability-showcase.md) | Spans, metrics, redaction and the scrape endpoint |
| [WhatsApp bot](docs/examples/whatsapp-bot.md) | A support bot with human handoff |
| [Social publisher](docs/examples/social-publisher.md) | Planner, approval, retries and reconciliation over five networks |
| [Avatar studio](docs/examples/avatar-studio.md) | Voice design, a consent gate and a restartable avatar job |
| [Safety gates](docs/examples/safety-gates.md) | Guardrails, an eval run and the ceiling of a personal access token |
| [Threads publishing](docs/examples/threads-publishing.md) | Publishing to Threads, retry and refusals against a fake |
| [Long task](Lari/Lari.Samples.LongTask/README.md) | A planned goal, approved, interrupted and finished from the stored plan |
| [Outcome review](Lari/Lari.Samples.OutcomeReview/README.md) | A post reviewed against a rubric until it passes |
| [Code execution](Lari/Lari.Samples.CodeExecution/README.md) | Code that calls a read-only tool from the provider's container (scripted API) |

The distributed sample, the framework feature examples and the full table of run commands are in the [example index](docs/examples/index.md).

### Where to go next

- Start the [community API](#run-the-community-api) and the [web host](#run-the-web-host), then read the [API README](Lari/Lari.AI.Api/README.md).
- Read the [architecture](docs/ARCHITECTURE.md), the [runtime guide](docs/runtime/index.md) and the [provider guide](docs/providers/index.md).
- Browse the [documentation index](docs/README.md), and the [changelog](CHANGELOG.md).

## Screenshots

The community web application, running against a live community stack with real data (Anthropic and Google Gemini answers, a documentation RAG collection with its entity graph, real runs, approvals and usage); the list and table screens and a few states that such a stack cannot show come from a synthetic demo host, as the gallery says. Select a picture to open the [full gallery](docs/frontend/screenshots.md), which also has the navigation map, every screen and state (154 images) and the screenshot script.

| | | | |
| --- | --- | --- | --- |
| [![Chat with an expanded memory save and knowledge search and the reply](docs/screenshots/ui/10-chat-tool-call.png)](docs/frontend/screenshots.md#10-tool-call-with-an-activity-label)<br>Chat with a tool call | [![Run trace listing the events of one run](docs/screenshots/ui/25-runs-trace.png)](docs/frontend/screenshots.md#25-run-trace)<br>Run trace | [![Agent catalog with the Agents and Hierarchy tabs](docs/screenshots/ui/15-agents-list.png)](docs/frontend/screenshots.md#15-agent-catalog)<br>Agent catalog | [![Editor of the host-defined default agent with Reset to default](docs/screenshots/ui/22-agents-host-agent-editor.png)](docs/frontend/screenshots.md#22-host-agent-customized)<br>Host agent, customized |
| [![Chat approval card with Decline and Authorize execution](docs/screenshots/ui/11-chat-approval-pending.png)](docs/frontend/screenshots.md#11-approval-in-the-conversation)<br>Approval in the chat | [![Pending approval of an inline tool call](docs/screenshots/ui/26-approvals-pending.png)](docs/frontend/screenshots.md#26-approvals-pending)<br>Approvals | [![RAG collection with documents](docs/screenshots/ui/30-rag-collections.png)](docs/frontend/screenshots.md#30-rag-collections-and-documents)<br>RAG collections | [![Budgets with live progress](docs/screenshots/ui/71-budgets-limits.png)](docs/frontend/screenshots.md#71-budgets)<br>Budgets |
| [![System status with the persistence summary and the modules](docs/screenshots/ui/54-system-status.png)](docs/frontend/screenshots.md#54-system-status-and-modules)<br>System status and modules | [![Module Configure dialog with typed fields](docs/screenshots/ui/59-system-module-configure-typed-fields.png)](docs/frontend/screenshots.md#59-module-settings-typed-fields)<br>Typed module settings | [![Pricing overrides](docs/screenshots/ui/66-pricing-overrides.png)](docs/frontend/screenshots.md#66-pricing-overrides)<br>Pricing overrides | [![Usage analytics costs by day, agent, user and model](docs/screenshots/ui/50-analytics-costs.png)](docs/frontend/screenshots.md#50-usage-analytics-costs-and-generation)<br>Costs |
| [![API tool with activity label and execution mode](docs/screenshots/ui/43-integrations-api-tool-activity-execution.png)](docs/frontend/screenshots.md#43-api-tool-activity-label-and-execution-mode)<br>API tool: activity label | [![Tenants with user counts](docs/screenshots/ui/61-tenants-list.png)](docs/frontend/screenshots.md#61-tenants)<br>Tenants | [![Dark theme sidebar with the grouped menu](docs/screenshots/ui/74-sidebar-dark.png)](docs/frontend/screenshots.md#74-dark-sidebar)<br>Dark sidebar | [![Chat on a tablet-width screen](docs/screenshots/ui/75-responsive-chat-tablet.png)](docs/frontend/screenshots.md#75-tablet-chat)<br>Tablet layout |
| [![Memory graph with the entities and relations extracted from the memories](docs/screenshots/ui/140-memory-graph-entities.png)](docs/frontend/screenshots.md#140-memory-graph-tab-entities-and-relations)<br>Memory graph | [![Entity drawer with a denied relation and its evidence](docs/screenshots/ui/142-memory-graph-entity-drawer.png)](docs/frontend/screenshots.md#142-memory-entity-drawer)<br>Graph evidence | [![Memory policy with the ranking strategy and tier weights](docs/screenshots/ui/145-memory-policy-ranking.png)](docs/frontend/screenshots.md#145-memory-policy-ranking-strategies)<br>Memory ranking | [![Embedding change that needs a re-embedding](docs/screenshots/ui/147-memory-policy-embedding.png)](docs/frontend/screenshots.md#147-memory-policy-embedding-change-needs-a-re-embedding)<br>Re-embedding guard |

## What is in the repository

| Path | Contents |
| --- | --- |
| `Lari/` | 63 NuGet library projects (the framework), the community HTTP API (`Lari.AI.Api`), 30 sample projects (applications, workers, clients and shared support, see the [example index](docs/examples/index.md)), 88 test projects and 4 support projects (benchmarks, test fakes and a test process host); 186 projects in `Lari.slnx`. |
| `frontend/` | `@lari/web` (shared React shell and extension SDK) and `apps/oss-web`, the community reference web host. |
| `helm/` | The `l4ri-app` and `l4ri-infra` Helm charts. |
| `scripts/` | Packing, provenance, container smoke and chart validation scripts. |
| `docs/` | Architecture, per-area guides, the operations runbooks (including the [real UI validation](docs/operations/real-ui-validation.md) of the console) and the documentation standard. |

## Quick start

### Requirements

- [.NET SDK 10.0.400](https://dotnet.microsoft.com/download/dotnet/10.0) or a later 10.0.4xx patch (`global.json` rolls forward on the patch band only)
- [Node.js](https://nodejs.org/en/download) 20 or later with npm, for the web host and its tests
- Git
- Docker Engine with the Compose plugin ([install guide](https://docs.docker.com/engine/install/)) for the containerized API/web host, the smoke scripts and the distributed sample; a Docker-compatible runtime for the optional Testcontainers integration suites
- `curl`, `openssl` and `python3` for the shell scripts under `scripts/` (each container smoke script checks for them); the image build script also uses `git`, `sha256sum`, `awk` and `cut`, which a standard Linux install already has. No script needs `jq` or `unzip`.
- [Helm](https://helm.sh/docs/intro/install/) 3 (CI uses v3.21.3), [kubectl](https://kubernetes.io/docs/tasks/tools/) and [k3d](https://k3d.io/#installation) only for the Kubernetes path (`helm/` and the chart scripts)
- [PowerShell 7](https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux) (`pwsh`) only for the `.ps1` scripts (`scripts/qa-integration.ps1`, `scripts/smoke-distributed.ps1`, `scripts/pack-*.ps1`); the PowerShell examples in this repository are not valid in Bash
- An OpenRouter key only for the live console-agent sample

Linux notes:

- Install the .NET SDK with the package feed of your distribution or with [`dotnet-install.sh`](https://learn.microsoft.com/dotnet/core/install/linux-scripted-manual#scripted-install) (`--channel 10.0.4xx`). An SDK installed under a user folder needs no registration: the CLI workspace sample hands its fake CLI the runtime root of the running host.
- `dotnet-install.sh` installs into `~/.dotnet` and does not change your shell: add `export DOTNET_ROOT="$HOME/.dotnet"` and `export PATH="$PATH:$HOME/.dotnet"` to `~/.bashrc`, or `dotnet` is not found in a new shell.
- Node.js 20 on Ubuntu or Debian: the [NodeSource instructions](https://github.com/nodesource/distributions) (`setup_20.x`, then `sudo apt-get install -y nodejs`) install a 20.x with npm; the default `nodejs` package of the distribution may be older than 20.
- On Ubuntu or Debian the helpers for the shell scripts install with `sudo apt-get install -y git curl openssl python3`.
- Run `dotnet`, `docker compose` and `bash scripts/...` in the same environment as the Docker daemon. A Linux Docker host on Windows (for example through WSL 2) works the same way.
- The persistence suite sets a 64000 open-file limit on its MongoDB container itself (a fresh Docker Engine defaults to 1024, under which MongoDB aborts). A suite that starts its own MongoDB another way needs the same limit; see the [scripts README](scripts/README.md#integration-test-runner).

### Build the framework

```bash
dotnet build Lari.slnx
```

The solution builds with warnings treated as errors.

### Run the community API

The API starts with in-memory stores and needs only an encryption key (at least 32 characters; there is no default):

```powershell
$env:LARI_ENCRYPTION_KEY = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project Lari/Lari.AI.Api/Lari.AI.Api.csproj
```

Bash (Linux, macOS):

```bash
export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32)"
export ASPNETCORE_URLS=http://localhost:8080
dotnet run --project Lari/Lari.AI.Api/Lari.AI.Api.csproj
```

`dotnet run` listens on `http://localhost:5000` unless `ASPNETCORE_URLS` is set, while the web host and the Compose file expect the API on port 8080; in PowerShell use `$env:ASPNETCORE_URLS = "http://localhost:8080"`.

With Docker (export the key as above, a Neo4j, a Redis and the MongoDB passwords (root, application and backup user) plus the MongoDB TLS directory, `export NEO4J_PASSWORD="$(openssl rand -hex 16)" MONGO_PASSWORD="$(openssl rand -hex 16)" MONGO_APP_PASSWORD="$(openssl rand -hex 16)" MONGO_BACKUP_PASSWORD="$(openssl rand -hex 16)" REDIS_PASSWORD="$(openssl rand -hex 16)"` and `bash scripts/mongo-tls.sh --out ./mongo-tls && export MONGO_TLS_DIR="$PWD/mongo-tls"`; the Compose file refuses to start without them; `scripts/local-stack.sh` does all of this for you), `docker compose -f Lari/Lari.AI.Api/compose.yaml --profile web up --build` starts the API on `http://localhost:8080`, the community web host on `http://localhost:3000`, and MongoDB, Redis (locks and cache), Qdrant and Neo4j (internal network only; MongoDB keeps users, module settings, provider keys, agents, chats and run history across restarts, Qdrant and Neo4j serve RAG; default modules enabled for the first tenant). To validate RAG end to end after adding an embedding key, follow [Validate RAG locally](docs/rag/validate-locally.md). State is kept in the `mongo-data` volume; `-f Lari/Lari.AI.Api/compose.no-persistence.yaml` returns to in-memory state, and `bash scripts/local-stack.sh` runs the stack with generated keys and keeps them between updates. The chat needs a provider and a default agent: for a first chat without any key, set `DefaultAgent__ChatClientName=local-echo` and `DefaultAgent__ModelId=local-echo-1` before `docker compose`, create the administrator and enable the `local-echo` module for the tenant (Administration, Platform setup, System, Status); see [First chat](Lari/Lari.AI.Api/README.md#first-chat) in the API README, which also covers OpenRouter, persistence and the default agent.

The simplest way to run that stack is `bash scripts/local-stack.sh update`: it generates the encryption key and the store passwords once, keeps them in a state file (mode 600) and starts MongoDB (persistence), Redis (locks and cache), Qdrant, Neo4j, the API and the web host. Running it again rebuilds and restarts keeping every volume, so what you configured stays; `bash scripts/local-stack.sh recreate` starts from nothing after a confirmation. See the [Api README](Lari/Lari.AI.Api/README.md#local-container) for the options (`--persistence mongodb|postgresql|memory`, `--no-web`).

### Run the web host

From the repository root, with Node.js 20 or later and the API running on port 8080:

```bash
npm ci --prefix frontend/packages/web
npm ci --prefix frontend/apps/oss-web
npm run dev --prefix frontend/apps/oss-web
```

See the [frontend README](frontend/README.md) for tests and packaging.

### Run the console-agent sample

```bash
export OPENROUTER_API_KEY="your-key"
export OPENROUTER_MODEL="openai/gpt-4o"
dotnet run --project Lari/Lari.Samples.ConsoleAgent -- "What is 258 plus 852?"
```

The sample registers a deterministic local `add` tool and sends the conversation to OpenRouter. Do not place provider keys in checked-in settings files.

### Run the distributed sample

The distributed example starts a control plane, two Retrieval workers and a Memory worker. Retrieval uses shared Qdrant storage because separate processes cannot share an in-memory vector store; deterministic embeddings mean no provider key is needed. The local smoke script starts an isolated temporary Qdrant container (or accepts `-QdrantUrl`), and Docker Compose includes Qdrant in its network.

Run the local-process smoke flow:

```powershell
./scripts/smoke-distributed.ps1
```

Or run the container topology:

```bash
docker compose -f Lari/Samples/Distributed/docker-compose.yml up --build --detach
```

Compose starts the containers before the applications finish starting. Wait for the seeded runtime overview to respond (the sample control plane does not expose `/health`):

```bash
curl http://localhost:8080/api/admin/runtime/overview/tenant-a
```

Then run the client:

```bash
dotnet run --project Lari/Lari.Samples.DistributedConsoleClient -- --base-url http://localhost:8080
```

The sample uses placeholder service tokens and cleartext HTTP/2 on a local development network. Replace those values and configure TLS or mTLS before any non-local deployment. Stop the containers with `docker compose -f Lari/Samples/Distributed/docker-compose.yml down`.

## Configuration

Hosts are configured through ASP.NET Core configuration (appsettings, environment variables with `__` separators, or a secret manager). Where to look:

| Topic | Where |
| --- | --- |
| API host settings, Redis, OpenRouter, default agent | [Community API README](Lari/Lari.AI.Api/README.md) |
| Module and provider settings (for example `Modules__neo4j__Uri`, `Lari:Providers:*`) | [Modules](docs/modules/index.md) and [providers](docs/providers/index.md) |
| Secrets and the encryption key (`LARI_ENCRYPTION_KEY`) | [Security guide](docs/security/index.md) and [administration](docs/administration/index.md) |
| Logs, traces and metrics (`Lari:Observability:*`) | [Observability](docs/observability/index.md) |
| CLI agent profiles (`Runtime:CliAgents:*`) | [CLI agents guide](docs/runtime/cli-agents.md) |
| Remote MCP allowed hosts, price catalog age, storage defaults (`Lari:Runtime:Mcp`, `Lari:Billing:CatalogStaleAfterDays`, `Modules:storage:*`) | [Operator policy settings](docs/security/index.md#operator-policy-settings), [billing](docs/core/billing-and-pricing.md#bundled-price-catalog), [storage usages](docs/storage/contracts-and-resolution.md#storage-usages-what-writes-where) |
| Frontend API URL (`LARI_API_URL`, `config.js`) | [Frontend](docs/frontend/index.md#host-runtime-configuration) |
| Chart values | [l4ri-app](helm/l4ri-app/README.md) and [l4ri-infra](helm/l4ri-infra/README.md) |

Never commit provider keys, OAuth values or the encryption key.

## Build, tests and packages

Build all projects and run the test suite from the repository root:

```bash
dotnet build Lari.slnx
dotnet test --solution Lari.slnx
```

The test projects are xunit v3 executables on Microsoft.Testing.Platform. To run one, use `dotnet run --no-build --project Lari/Lari.AI.Runtime.Tests`; add `-- --filter-class "*ClassName*"` to narrow it. Some integration coverage uses Testcontainers and needs Docker; on a machine whose Docker image cache is empty the first run downloads about 5 GB, and `bash scripts/pull-test-images.sh` pulls those images first, one after the other (optional; see [scripts/README.md](scripts/README.md#deterministic-tests)). Unit and contract tests for Core, Runtime, Channels, Social and Distribution use in-memory implementations and do not require paid provider accounts.

The 63 framework packages can be packed to a local feed with an explicit version:

```powershell
$version = "0.1.0-local.1"
$feed = Join-Path $env:TEMP "l4ri-feed-$version"
./scripts/pack-framework.ps1 -Version $version -OutputDirectory $feed
```

See [local package-feed instructions](docs/local-package-feed.md) before using the temporary artifacts. They are validation packages and must not be published as releases.

## Kubernetes deployment

The product chart for the community API and web host is [l4ri-app](helm/l4ri-app/README.md).
Optional shared dependencies (MongoDB, Redis, Qdrant, Kafka, Neo4j, and
S3-compatible storage) live in the separate [l4ri-infra chart](helm/l4ri-infra/README.md).
The API host keeps its state in MongoDB when `api.secrets.mongoConnectionString` (or an existing Secret) provides one and in memory otherwise; review the chart limits
and persistence settings before using it beyond a single-replica development
installation.

## Documentation

Start at the [documentation index](docs/README.md). Frequently used guides:

- [Architecture](docs/ARCHITECTURE.md) and [library project inventory](docs/packages/index.md)
- [Providers](docs/providers/index.md), the [VoiceStudio adapter](docs/providers/voicestudio.md), and [CLI agents](docs/runtime/cli-agents.md)
- [Storage](docs/storage/index.md), [persistence](docs/persistence/index.md), [documents and OCR](docs/documents/index.md)
- [Channels](docs/channels/index.md), [Social](docs/social/index.md), [distributed execution](docs/distribution/index.md), [streaming](docs/streaming/index.md), [observability](docs/observability/index.md)
- [Frontend](docs/frontend/index.md), [host API](docs/web/host-api.md) and [API reference](docs/api/index.md)
- [Examples](docs/examples/index.md), [local package feed](docs/local-package-feed.md), [developer scripts](scripts/README.md)
- [Changelog](CHANGELOG.md)

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md), the [code of conduct](CODE_OF_CONDUCT.md), [SECURITY.md](SECURITY.md), and the [security controls guide](docs/security/index.md) before opening a change. Changes to public contracts should include tests and documentation for their consumers.

## License

Lari.AI is open source software distributed under a dual licensing model.

- **Open source (AGPL):** the source is available under the [GNU Affero General Public License, version 3 or later](LICENSE) (SPDX `AGPL-3.0-or-later`). You may use, modify and redistribute it under those terms; if you run a modified version as a network service, the AGPL requires you to offer its source to the users of that service.
- **Commercial License (paid):** uses that the AGPL does not suit, such as embedding Lari.AI in a proprietary product or hosting it without publishing your changes, need a separate commercial agreement with the Lari.AI maintainers. Write to andrebc@gmail.com.

See the [licensing guide](docs/licensing.md).

Copyright © 2026 Lari.AI contributors and respective copyright holders.
