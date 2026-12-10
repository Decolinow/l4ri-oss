# Changelog

This project follows pre-1.0 versioning. Public packages and charts use the same version unless a package-specific note says otherwise. Dates are not recorded; the release date is set when a version is tagged.

<!-- changelog:auto:start 0.1.0-beta-02 -->
## 0.1.0-beta-02

### Breaking changes

- Provider factories throw LariException (category InvalidRequest, naming the parameter) instead of ArgumentException, InvalidOperationException or KeyNotFoundException when a required parameter is missing or a value is invalid; code that catches the old types must catch LariException (a URL rejected by the operator host policy and an unsupported module name still throw ArgumentException)
- POST /api/lari/sessions answers 201 Created with a Location header instead of 200 OK, and the tenant is always the caller's claim (tenantId in the body is not read)
- Admin API: a duplicate memory policy name, a duplicate chat, media or embedding price override and a duplicate RAG policy name answer 409 Conflict instead of 400 Bad Request
- Social: the X, LinkedIn, Instagram and Facebook status adapters answer Unknown (with the HTTP status as ErrorCode) for HTTP 401 and 403 instead of Failed, because a refused credential says nothing about the post

### Added

- **providers:** Allow http to a listed private-network address for VoiceStudio
- **providers:** VoiceStudio service status and profile removal
- **providers:** Report whether the VoiceStudio model finished loading
- **web:** Aligned list zones, KPI grids and single-line toolbar
- **web:** Usable run filters, id cell, two-line toolbar, tab bar and list fixes
- **web:** Export the shared status registry and the safe link helper from the UI surface
- **web:** A navigation entry can carry a count badge (LariNavigationItem.badge, a function of the host context; shown next to the label and in the accessible name, 99+ from 99), and a navigation group can set leafWhenSingle so that its only visible entry is shown at the top level of the sidebar
- **web:** LariApplication accepts landingPath, the route that opens at the root address instead of the chat (when it is registered and visible to the user); the chat stays reachable at the new /chat route, and "Back to home" goes to the landing route
- **gemini:** The Gemini media module now offers text to speech (Interactions API, WAV output, prebuilt or custom voice, style prompt)

### Changed

- **web:** Data-table controls, copy chips, pagination, number-input steppers and tab strips are 44 px high for a coarse pointer or a window up to 768 px (tablet widths); desktop sizes are unchanged
- **web:** Status probes report a timeout or a cancellation as Unhealthy instead of rethrowing it, so a slow dependency no longer logs an unhandled exception
- **web:** The console start asks the sign-in options and the profile at the same time instead of in turn, and apiFetch keeps one identity until the access token changes
- **web:** The SignalR client, the markdown parser and its sanitiser are loaded on first use instead of with the entry chunk (about 132 kB less before the first screen); the first message of a visit shows as plain text until the parser has arrived
- API: POST /api/lari/sessions answers 201 Created with the session and a Location header; the tenant is always the caller's claim and tenantId in the body is not read
- API: a token budget with a per-conversation or per-embedding limit may have limit 0, meaning no aggregate cap for the period (stored with isUnlimited true); every other budget needs a limit above zero
- Documents: the parsing overloads that take no tenant never run OCR (ocr = skipped_no_tenant); OCR runs only when a tenant is passed and the tesseract module is enabled for it
- Email: when SendGrid answers without X-Message-Id the result has no external message id (null) instead of reporting the idempotency key as one
- Social: the X, LinkedIn, Instagram and Facebook status adapters answer Unknown for HTTP 401 and 403 with the HTTP status as ErrorCode (a Facebook lookup that Graph rejects with error code 190 or 10 on another status stays Failed), and the YouTube adapter maps uploadStatus uploaded to Processing; only processed is Published
- Google Vertex and media: Veo resolution is the module parameter VideoResolution (720p by default, 1080p or 4k); Imagen and Veo provider failures are LariException with a category, including a Veo operation still running when the polling attempts end (ModelUnavailable, not TimeoutException); the Vertex client metadata reports ApiEndpoint before Location as its provider URI
- Providers: every provider factory throws a LariException of category InvalidRequest that names the parameter when a required one is missing or blank or a value is invalid, instead of ArgumentException, InvalidOperationException or KeyNotFoundException; a base URL or endpoint rejected by the operator host policy still throws ArgumentException, and so does an unsupported module name
- Providers: structured-output schemas sent to Anthropic and Gemini are a sanitized copy without the keywords those providers reject (numeric and string bounds, large array bounds, open additionalProperties, not; oneOf becomes anyOf) while the full schema still validates the answer; the Gemini image module uses generate-content by default for gemini-3.1-flash-lite-image
- Gemini image: ImageGenerationRequest.ModelId (optional, additive) runs one request with another model than the module ImageModel; size rules and API surface follow that model and the result reports it
- Gemini image: an explicit ImageApi of the google-gemini-media module is kept when a request names another image model, and a failed image call names the model and the API and logs the HTTP status, the code and the bounded, key-free error body
- Admin API: a duplicate memory policy name or chat, media or embedding price override answers 409 Conflict on create and update (it was 400), as RAG policies, prompts, skills and placeholders already did; the RAG policy create route documentation now says 409 as well
- Helm: api.secrets.existingSecret of the l4ri-app chart is rendered through tpl, so the Secret name can be a template such as {{ .Release.Name }}-api-secrets; a plain name renders as before
- Web: the Users and Tenants screens read the profiles of a user answer as objects, as bare text or as a mix, and the user editor sends only isActive and profileIds
- Web: LariDataTable adapts to the width of its container instead of scrolling inside its card (record rows, priority tables with a row detail, a master-detail panel docked from 960 px) and assumes a 1280 px container where nothing can be measured; the run history, users, user memories and usage tables use it, and the Agents tab asks once for agents and tools

### Fixed

- **web:** Fade the overflowing edge of a tab bar instead of cutting a label
- **web:** Record-row fields use the full line, lone sort stays beside the search, ids in the audit detail, description colon
- **web:** Tool chips stay inside their cell, permission names break after dots, narrower actor and event columns in the audit trail
- **web:** Cap the value box of a record-row field at its column so a long chip stays inside it
- **web:** Widen skill descriptions
- **pollinations:** An optional model discovery endpoint with an invalid JSON body is skipped instead of failing the catalog

### Documentation

- **screenshots:** The screenshot gallery shows the current adaptive lists; 38 images were retaken from a synthetic demo host

<!-- changelog:auto:end 0.1.0-beta-02 -->

## 0.1.0-beta-01 — first public beta

Lari.AI is a modular .NET framework for building AI agent systems: a governed run loop, tools with approvals, retrieval and memory, provider and channel adapters, durable stores, tenancy and observability, plus a community API host and a React web console. It is licensed under the GNU Affero General Public License, version 3 or later (SPDX `AGPL-3.0-or-later`), with a separate commercial license for uses the AGPL does not suit (see [licensing](docs/licensing.md)); third-party dependencies keep their own licenses. Start with the [README](README.md), then the [documentation index](docs/README.md) and the [offline examples](docs/examples/index.md), which run with no key and no network.

### What is included

#### Agent runtime
- **Run loop.** A streaming loop with tool calls, timeouts, cancellation, checkpoints and stale-run recovery. `RuntimeLimits` bounds each run (iterations, tool calls, delegation, a 5 minute run, a 60 second tool call and a 5 minute model-stream idle timeout by default; no limit on a duration only by passing zero). See [execution loop](docs/runtime/execution-loop.md).
- **Tools and approvals.** Tool risk levels, durable approvals decided in the chat or the Approvals screen, background tools that return an action id at once, and built-in RAG, memory, file and network tools. See [built-in tools](docs/runtime/built-in-tools.md) and [background tools](docs/runtime/background-tools.md).
- **Delegation.** A built-in orchestrator, child runs with depth and child limits, refusal of self and cyclic delegation, and access filtering. See [orchestration](docs/runtime/default-agent-orchestration.md).
- **Hooks and placeholders.** Event hooks with a condition grammar and placeholder substitution with trust rules. See [hooks](docs/runtime/hooks-and-placeholders.md) and [placeholders](docs/placeholders/index.md).
- **Budgets.** Token and cost budgets that alert or refuse. See [budgets, memory and identity](docs/core/budgets-memory-identity.md).
- **Workspaces and long input.** File tools over a private agent workspace; a chat message over the inline limit is saved as a file and the agent gets a preview and the path. See [long input](docs/runtime/long-chat-input.md).
- **Compaction and prompt cache.** History compaction that keeps the request prefix stable, and skill tools appended so the provider cache survives. See [execution loop](docs/runtime/execution-loop.md) and [skills and the prompt cache](docs/skills/prompt-caching.md).
- **Structured output.** `ResponseSchema` on an agent, using each provider's own mechanism. See [providers](docs/providers/index.md#structured-output-by-provider).

#### CLI agents
- **Claude Code, Codex and OpenCode** run as agents (opt-in, off by default) with a loopback MCP tool bridge. Through it a CLI agent gets the agent's read-only tools, skills (`search_skills`, `read_skill`), MCP-server tools, typed workspace operations, delegation, citations, text artifacts and durable approvals with pause and resume, plus session resume for Claude Code and Codex. A metering gateway can cap tokens and USD per attempt. See [CLI agents](docs/runtime/cli-agents.md).
- **What the bridge cannot do:** it offers only read-only tools that need no approval, a CLI that lists tools only when it connects does not see tools a skill grants afterwards, and MCP prompts and resources are not bridged.

#### Providers
- **Chat and embeddings:** Anthropic (chat only), OpenRouter, Z.AI, Google Vertex AI, Google Gemini (API key), Amazon Bedrock and Pollinations, plus an offline, keyless `local-echo` provider for trials and tests. See [providers](docs/providers/index.md) and the [Gemini guide](docs/providers/gemini.md).
- **Media:** image, speech, voice design and cloning, video and talking-avatar adapters (OpenAI, Google Imagen and Veo, Gemini, ElevenLabs, Runway, fal, HeyGen, ComfyUI, MuseTalk, VoiceStudio, Pollinations) behind provider-neutral generation contracts with restartable asynchronous jobs. See [generation](docs/core/generation.md).

#### Skills, prompts, MCP and tools
- **Skills and prompts.** A tenant skill catalog with progressive disclosure and `SKILL.md` import and export; a reusable prompt catalog with nested expansion. See [skills](docs/skills/index.md) and [prompts](docs/prompts/index.md).
- **MCP.** A client over `stdio`, Streamable HTTP and HTTP with SSE, remote servers limited to operator-listed hosts, secret-based authentication and OAuth sign-in. See [MCP servers](docs/runtime/mcp-servers.md).
- **API tools and secrets.** Per-tenant managed API tools and MCP servers with review and enablement; tenant secrets encrypted at rest, write-only after creation, referenced by key from tools and servers. See [RAG: managed tools](docs/rag/index.md#managed-api-tools) and [security](docs/security/index.md#secrets-and-encrypted-storage).

#### Memory and retrieval
- **Memory.** Full-text, vector and graph memory tiers with governance and ranking policies (five ranking strategies, per-tier weights, optional model reranking, a relevance floor, an opt-in auto-inject budget), embeddings chosen per tenant policy with a guarded reindex, tenant policy templates, user memories and `save_memory` and `search_memory` tools. A **memory graph** shows what the install remembers about one user as a memory map (always available) or as entities and relations extracted from the memories with grounded evidence quotes (opt in, the provider and model are set per tenant policy, relations are verified, negated statements are kept with their polarity), under Administration, Memory, Graph; recall can use the graph behind its own switch. See [budgets, memory and identity](docs/core/budgets-memory-identity.md) and the [administration guide](docs/administration/index.md#memory-graph).
- **Memory search audit.** Each search is audited with the tier scores (keyed by backend name), the fusion score and the final score of the first returned memory, and the number of memories returned. See [memory configuration](docs/core/budgets-memory-identity.md#search-configuration).
- **RAG.** Collections and documents, upload preview, `search_knowledge_base` and `search_document`, hybrid vector and keyword search with rank fusion, optional reranking, query expansion, a relevance floor and agent search policies. See [RAG](docs/rag/index.md).
- **Chunking.** Markdown-aware and semantic chunkers that keep section paths and page and character locations. See [chunking strategies](docs/rag/index.md#chunking-strategies).
- **Knowledge graph.** Entity extraction into a document graph, per-document rebuild, and graph retrieval. See [RAG](docs/rag/index.md) and [vector and graph storage](docs/persistence/vector-and-graph-storage.md).
- **Stores.** In-memory, Qdrant (vectors) and Neo4j (graph and graph memory). The web console has a shared graph explorer. See [graph explorer](docs/frontend/graph-explorer.md).

#### Document parsing
- **Formats.** PDF text layer, Word, Excel, text, CSV, JSON and HTML, and Tesseract OCR for embedded images. See [documents](docs/documents/index.md).
- **Word.** Hyperlinks, fields, content controls, text boxes, tracked-change insertions, footnotes and endnotes, headers and footers, nested lists, merged and nested table cells, and document properties.
- **Excel.** Visible sheets as tables, cells rendered as the workbook shows them, merged cells, chart titles and series, named ranges, images and properties; hidden sheets are skipped by default.
- **PDF.** Headings from font size and the outline, tables, link targets, form fields, document properties and joined hyphenated line ends.
- **Options and limits.** `DocxParseOptions`, `ExcelParseOptions` and `PdfParseOptions` (see [parse options](docs/documents/index.md#parse-options)); upload size limits and a zip-bomb guard.

#### Channels and social
- **Channels.** HTTP and SignalR with replay from a sequence number, gRPC, WhatsApp Cloud API (signed webhooks, debounce, the 24-hour window, delivery statuses) and governed email through SendGrid. See [channels](docs/channels/index.md) and [host API](docs/web/host-api.md).
- **Social publishing.** Facebook Page, Instagram, TikTok, YouTube, LinkedIn and X behind one publishing contract with idempotency keys, scheduling and stable error kinds. See [social](docs/social/index.md).

#### Storage and persistence
- **Object storage.** Local disk, Amazon S3, Google Cloud Storage and Azure Blob behind one file contract, with named storage usages and per-tenant preferences. See [storage](docs/storage/index.md).
- **Persistence.** MongoDB is the default of the community stack; PostgreSQL is an option; in-memory stores serve development and tests. Redis is coordination only (locks, cancellation, idempotency, event bus), never persistence. See [persistence](docs/persistence/index.md).
- **Streaming and distribution.** Run-event sinks including an idempotent Kafka producer, and a control plane with module workers over gRPC and signed, replay-protected tenant claims. See [streaming](docs/streaming/index.md) and [distribution](docs/distribution/index.md).

#### Tenancy, access and billing
- **Tenancy and access.** Tenant-scoped data and policy, a tenant catalog with single-tenant and multi-tenant modes, access profiles with delegated administration, local sign-in, Google and GitHub OAuth, TOTP multi-factor authentication, login lockout and a security audit trail. See [administration](docs/administration/index.md) and [security](docs/security/index.md).
- **Billing.** A usage ledger with cache-aware costs, a bundled dated price catalog, price overrides for any model kind, per-tenant, user and agent budgets and usage analytics. See [billing and pricing](docs/core/billing-and-pricing.md).
- **Parquet export.** An optional export of the usage ledger, generation rows and daily rollups to object storage. See [usage export](docs/operations/usage-export.md).

#### Observability and operations
- **Telemetry.** OpenTelemetry traces with one span tree per run, metrics, structured logs with redaction, Loki, OTLP and Elasticsearch sinks, and a Prometheus scrape endpoint. See [observability](docs/observability/index.md).
- **Reference stack.** An opt-in Compose overlay and Helm templates for Loki, Prometheus, Grafana, Tempo and an optional MongoDB exporter, with eight generated Grafana dashboards and opt-in alert rules. See [dashboards](docs/observability/index.md#dashboards) and [alerts](docs/operations/alerts.md).
- **Health and backups.** Health probes, a System status screen with dependency health and storage figures, and MongoDB backup and restore (script, scheduled overlay and Helm CronJob). See [operations](docs/operations/index.md) and [MongoDB backup](docs/operations/mongodb-backup-restore.md).

#### Web console and SDK
- **Console.** A React console with chat (conversation settings and the agent selector beside the composer, a New conversation button), run trace, an approvals inbox and eighteen admin screens, including an agent hierarchy tree, a pricing screen, typed module settings and a RAG and memory graph. See [frontend](docs/frontend/index.md) and [administration screens](docs/frontend/administration.md).
- **Look and access.** Light and dark themes, a phone and tablet layout, keyboard support and screen-reader announcements, documented in a [screenshot gallery](docs/frontend/screenshots.md) and the [style guide](frontend/STYLEGUIDE.md).
- **`@lari/web`.** The shared shell and extension SDK: module descriptors, authentication and tenant context, shared UI. See the [frontend README](frontend/README.md).

#### Packages and deployment
- **Packages.** 59 NuGet library projects, the npm package `@lari/web`, and the Helm charts `l4ri-app` and `l4ri-infra`, all at this version. See the [package inventory](docs/packages/index.md).
- **Host composition is public API.** A host outside this repository composes what the reference host composes, through documented public types and methods and with no `InternalsVisibleTo` grant: `CoreApiPersistenceSelection`, `ReplicatedModeOptions`, `LoginAttemptStoreSelection`, `AddLariApiAccessCache` and `EnableLariApiConfiguredRagBackendsAsync` in `Lari.AI.Hosting`; `AddLariApiCorePersistenceStores` in `Lari.AI.Hosting.Status`; `RunLariApiMongoMigrationsAsync` in `Lari.AI.Persistence.MongoDB`; `AddLariApiQdrantVectorStorage` in `Lari.AI.VectorStorage.Qdrant`; `AddLariApiNeo4jGraphStorage` in `Lari.AI.Graph.Neo4j`; and the Prometheus scrape endpoint (`ApiScrapeEndpointOptions`, `AddLariApiPrometheusScrapeEndpoint`, `MapLariApiScrapeEndpoint`) in `Lari.AI.Observability.Hosting`. See [host composition packages](docs/web/host-api.md#host-composition-packages).
- **Compose.** A local stack for the API and web host with MongoDB, Qdrant, Neo4j and Redis. See the [API README](Lari/Lari.AI.Api/README.md) and [frontend hosting](docs/frontend/hosting.md).
- **Helm.** `l4ri-app` for the API and web host (bundled MongoDB, Qdrant, Neo4j and Redis) and `l4ri-infra` for optional shared infrastructure. See [l4ri-app](helm/l4ri-app/README.md) and [l4ri-infra](helm/l4ri-infra/README.md).
- **Helm extension points.** `l4ri-app` accepts `api.strategy`, `api.tmp.sizeLimit`, `api.workspace.sizeLimit` and `api.secrets.injectAllKeys` with `api.secrets.allowedKeys`, and renders `api.extraEnvFrom`, `api.extraVolumes` and `api.podAnnotations` through `tpl`, so a chart that depends on it can set an update strategy, bound the temporary volumes, restrict the Secret keys injected into the pod and name its own ConfigMaps. Defaults render unchanged. See [l4ri-app](helm/l4ri-app/README.md#consumer-extension-points).

#### Validation and tests
- **Real-world validation.** A repeatable harness that drives a running host with real providers, and a browser-driven validation of the console. See [real-world validation](docs/operations/real-world-validation.md) and [real UI validation](docs/operations/real-ui-validation.md).
- **Tests.** Unit, contract and architecture tests, opt-in integration suites against real MongoDB, PostgreSQL, Redis, Qdrant and Neo4j, and fifteen offline example applications. See the [persistence integration tests](docs/operations/integration-tests.md) and the [coverage map](docs/operations/real-test-coverage-map.md).

### Known limitations

- Real-provider validation rounds covered chat and embeddings on Anthropic, Google Gemini and OpenRouter. The other provider, channel, social and CLI-agent adapters are covered by fakes, fixtures and scripted endpoints; opt-in live suites exist, but no run against those real services has been recorded. See [live provider tests](docs/operations/live-provider-tests.md).
- CLI agents are isolated by process and directory, not by container; hooks and triggers are not available to them; artifacts are text files kept for a short time. See [CLI agents](docs/runtime/cli-agents.md#security-and-known-limits).
- PDF: the reading order of a multi-column page is not recovered, tables and headings are inferred heuristically, and a scanned page needs OCR on its embedded images. Word has no page numbers and does not read shapes other than text boxes, SmartArt or equations. Excel formulas are read as the value last saved, never recalculated. See [parser behavior and limits](docs/documents/index.md#parser-behavior-and-limits).
- The community host starts in single-tenant mode; a multi-tenant host is an administrator switch. See [administration](docs/administration/index.md).
- The Helm replicated install and the multi-node cluster verification are documented, and no cluster run of them is recorded. See [replicated install](docs/operations/replicated-install.md) and [cluster verification](docs/operations/helm-cluster-verification.md).
- The packages and charts are built from source and are not published to a registry; the repository is not tagged.

- Memory graph extraction was measured on a 150-item synthetic corpus, three runs with one chat provider and model (Anthropic `claude-haiku-5-5`; method and figures in [real-world validation](docs/operations/real-world-validation.md#memory-graph-extraction-evaluation)): entity recall 96.7%, relation recall 94.1%, relation precision 98.5%, no persisted entity hallucination, and no injection item persisted a forbidden name. The model samples (no temperature is sent), so two runs can persist a different but valid graph for the same memory. The labels have one annotator, and a memory of one sentence that names more than 12 entities is cut to 12.

### Not included

- Product-specific APIs, workflows, screens and modules; the community host composes only the generic modules.
- Model runtimes and GPU services for the local media providers (MuseTalk, VoiceStudio, ComfyUI); the operator hosts them.
