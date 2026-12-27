# Lari.AI framework documentation

This documentation describes the reusable packages and frontend maintained in the open source `l4ri` repository. Product modules, product APIs and their screens belong to consuming applications or separate add-on repositories. It is licensed under the GNU AGPL 3.0 or later; a separate commercial license is available (see the [licensing guide](licensing.md)).

An adopting application owns its authentication policy, product APIs and product-specific screens, and configures credentials, callback origins, encryption keys, durable stores and the optional packages it loads. The framework supplies contracts, execution, host integrations and a shared frontend base.

Start with the [project README](../README.md) for the pitch, the quick start and the package overview.

## Architecture

- [Architecture](ARCHITECTURE.md): dependency rules and project boundaries.
- [Library project inventory](packages/index.md): the framework library projects that are packed for NuGet and the release boundary.
- [Core contracts](core/index.md): domain types and ports. Details: [agents and runs](core/agents-and-runs.md), [tools, hooks and placeholders](core/tools-hooks-placeholders.md), [budgets, memory and identity](core/budgets-memory-identity.md), [prompts](prompts/index.md), [skills](skills/index.md), [ports and store interfaces](core/ports-and-interfaces.md), [billing and pricing](core/billing-and-pricing.md), [generation contracts](core/generation.md).
- [Runtime](runtime/index.md): execution loop, tools, hooks and diagnostics. Details: [execution loop](runtime/execution-loop.md), [built-in tools](runtime/built-in-tools.md), [prompt catalog](prompts/index.md), [skills](skills/index.md), [dependency injection and tool discovery](runtime/di-and-tool-discovery.md), [hooks and placeholders](runtime/hooks-and-placeholders.md), [DefaultAgent orchestration](runtime/default-agent-orchestration.md), [MCP servers](runtime/mcp-servers.md), [background tools](runtime/background-tools.md), [problem reports](runtime/report-problem.md), [long chat input](runtime/long-chat-input.md), [chat image attachments](runtime/chat-image-attachments.md), [image quality loop](runtime/image-quality-loop.md), [security and diagnostics](runtime/security-and-diagnostics.md). Skills: [conversation activation](skills/conversation-activation.md) and [prompt caching](skills/prompt-caching.md).
- [Modules and optional packages](modules/index.md): how adapters register and compose with a host.
- [Frontend](frontend/index.md): shared shell, authentication, chat, run trace, the module extension contract, runtime configuration and build commands. See also the [screenshot gallery](frontend/screenshots.md), the [administration screens](frontend/administration.md), [hosting and runtime configuration](frontend/hosting.md), the [agent editor](frontend/agent-editor.md), [preferences and personal memory](frontend/preferences.md), the [form and control conventions](frontend/forms.md) and the [RAG graph explorer](frontend/graph-explorer.md).

## Host integration

- [ASP.NET Core host integration](web/index.md) ([host API guide](web/host-api.md): authentication, tenant and rate-limit ownership) and [API reference](api/index.md).
- [Administration](administration/index.md) and its [console screens](frontend/administration.md), [security](security/index.md) (including the [operator policy settings](security/index.md#operator-policy-settings)), [RAG and managed integrations](rag/index.md) (with [local validation](rag/validate-locally.md)) and [placeholders](placeholders/index.md).

## Capabilities

- [AI providers](providers/index.md): provider packages and configuration. Shared parameters and legacy host keys: [configuration reference](providers/configuration-reference.md). Media provider guides: [ComfyUI](providers/comfyui.md), [ElevenLabs](providers/elevenlabs.md), [fal](providers/fal.md), [Google Gemini](providers/gemini.md), [HeyGen](providers/heygen.md), [MuseTalk](providers/musetalk.md), and [VoiceStudio](providers/voicestudio.md). See also [token pricing sources](providers/token-pricing.md).
- [CLI agents](runtime/cli-agents.md): Claude Code, Codex and OpenCode as agents, with the optional workspace, approvals, resume and structured-output extensions. Design rationale: [technical specification](runtime/anthropic-and-cli-agents.md).
- [Persistence](persistence/index.md): MongoDB, PostgreSQL, Redis, Qdrant and Neo4j support boundaries; see also the [provider selection](persistence/providers.md) and [vector and graph storage](persistence/vector-and-graph-storage.md).
- [Object storage](storage/index.md): contracts, adapters and resolution. Details: [contracts and resolution](storage/contracts-and-resolution.md), [providers](storage/providers.md), [administration and preferences](storage/admin-and-preferences.md), [channel integration](storage/channel-integration.md).
- [Voice](voice/index.md): audio input, spoken replies, conversation mode and local speech.
- [Smart home](home/index.md): Home Assistant tools, risk classes and confirmations.
- [Work plans](runtime/plans.md): long tasks split into checked tasks.
- [Guardrails](security/guardrails.md): checks on model input, output, tool calls and retrieved content.
- [Documents and OCR](documents/index.md): parsing, chunking and Tesseract.
- [Channels](channels/index.md): shared messaging contracts and adapters (Alexa, Email, gRPC, Telegram, WhatsApp). Each adapter has its own guide: [Alexa](channels/alexa.md), [Email](channels/email.md), [gRPC](channels/grpc.md), [Telegram](channels/telegram.md) and [WhatsApp](channels/whatsapp.md).
- [Social](social/index.md): publishing contracts and adapters for public social networks, and how they differ from channels ([Channels versus Social](social/channels-versus-social.md)). Guides: [platform metadata and validators](social/platform-metadata.md), [LinkedIn](social/linkedin.md), [Meta](social/meta.md), [TikTok](social/tiktok.md), [X](social/x.md) and [YouTube](social/youtube.md).
- [Distributed execution](distribution/index.md): control plane, workers, transport and failure behavior.
- [Event streaming](streaming/index.md): event routing and the Kafka sink.
- [Observability](observability/index.md): logging, OpenTelemetry and usage analytics, with a Grafana LGTM reference path (Loki, Tempo, Prometheus); collectors, backends and dashboards are deployment-owned. See also [contract tests](observability/contract-tests.md) and [load tests](observability/load-tests.md); operations guides: [alert rules and runbooks](operations/alerts.md), [Redis alerts](operations/redis-alerts.md), [performance and log levels](operations/performance-and-log-levels.md) and [resource sizing](operations/resource-sizing.md).

## Operations and development

- [Examples](examples/index.md): [framework features](examples/framework-features.md), the [distributed sample](examples/distributed.md), the [WhatsApp support bot](examples/whatsapp-bot.md), the [social publishing pipeline](examples/social-publisher.md), the [multi-tenant host](examples/multi-tenant-host.md), the [cost governance example](examples/cost-governance.md), the [event streaming example](examples/event-streaming.md), the [governed tools example](examples/governed-tools.md), the [safety gates example](examples/safety-gates.md), the [Threads publishing example](examples/threads-publishing.md), the [agent team example](examples/agent-team.md), the [avatar studio example](examples/avatar-studio.md), the [observability showcase](examples/observability-showcase.md), the [CLI agent workspace](examples/cli-workspace.md), the [resilient runs example](examples/resilient-runs.md) and the [template for a new offline sample](examples/sample-template.md).
- [Support agent with retrieval and memory](examples/support-agent.md): an offline example of `search_knowledge_base`, `search_document`, `save_memory` and `search_memory`.
- [Document question answering with OCR and citations](examples/document-qa.md): an offline example with Word, PDF, workbook and image documents, OCR and a citation checker.
- [Graph and vector retrieval comparison](examples/retrieval-lab.md): an offline lab that scores five retrieval configurations with recall, MRR and nDCG.
- [LGPD personal-data detection](examples/lgpd-scan.md): an offline screening example with parsing, OCR, a typed-tool agent and a report.
- [Operations and deployment](operations/index.md): image smoke checks, scripts and Helm deployment guides. Pages: [container smoke tests](operations/container-smoke-tests.md); [MongoDB hardening, backup and restore](operations/mongodb-backup-restore.md); [replicated install](operations/replicated-install.md); [Parquet export of the usage data](operations/usage-export.md); [Docker-backed integration tests](operations/integration-tests.md); [Helm cluster verification](operations/helm-cluster-verification.md); the [real-world validation](operations/real-world-validation.md) harness with its [coverage map](operations/real-test-coverage-map.md), [UI counterpart](operations/real-ui-validation.md) and [parsing fixtures](operations/rag-parsing-fixtures.md); and [live provider tests](operations/live-provider-tests.md), the runbook for the opt-in live suites of the providers, social networks, channels and VoiceStudio.
- [Local package feed](local-package-feed.md): build and consume the package set from this repository.
- Helm charts: [l4ri-app](../helm/l4ri-app/README.md) (community API and web host) and [l4ri-infra](../helm/l4ri-infra/README.md) (optional shared dependencies).
- [Developer scripts](../scripts/README.md) and the [observability tools](../scripts/observability/README.md).

## Project and release

- [Changelog](../CHANGELOG.md) and [upgrade notes](upgrading.md).
- [Contributing](../CONTRIBUTING.md), [code of conduct](../CODE_OF_CONDUCT.md) and [security policy](../SECURITY.md).
- [Licensing guide](licensing.md).
