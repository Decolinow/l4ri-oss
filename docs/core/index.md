← [Documentation home](../README.md)

# Core — contracts and domain model

**Capability:** provider-neutral domain types and abstractions every other capability
depends on. **Project:** `Lari.AI.Core`. **Dependency rule:** Core depends on
nothing outside the .NET base library and `Microsoft.Extensions.AI` — every
other project depends on it, never the reverse (`Applications → Web/Hosting →
Runtime → Core`, adapters depend on `Core` + the external SDK only). See the
[framework architecture](../ARCHITECTURE.md) for package dependency rules and
the [Core source](../../Lari/Lari.AI.Core) for the current contract definitions.

## Namespace map

Every capability folder of `Lari.AI.Core` uses the namespace `Lari.AI.Core.<Area>.Domain` for records and enums and
`Lari.AI.Core.<Area>.Ports` for interfaces. The folder name is the area name; the small `Paging`, `Privacy`
and `Webhooks` folders use one namespace, `Lari.AI.Core.<Area>`.

| Area | Namespaces | Contents | Guide |
| --- | --- | --- | --- |
| Agents | `Agents.Domain`, `Agents.Ports` | `AgentDefinition`, routing, skill and subagent records; runtime, registry, executor, hook, access-policy and CLI approval/session ports | [Agents & Runs](agents-and-runs.md) |
| Runs | `Runs.Domain`, `Runs.Ports` | `AgentRun`, `RunStep`, checkpoints, step idempotency, limits; run, event, checkpoint and cancellation stores | [Agents & Runs](agents-and-runs.md) |
| Conversations | `Conversations.Domain`, `Conversations.Ports` | `ChatSession`, `ChatMessageRecord`, chat persistence | [Agents & Runs](agents-and-runs.md) |
| Tools | `Tools.Domain`, `Tools.Ports` | Tool descriptors, `ToolRisk`, exposure mode, registries, invokers, discovery attributes | [Tools, Hooks & Placeholders](tools-hooks-placeholders.md) |
| Placeholders | `Placeholders.Domain`, `Placeholders.Ports` | Definitions, descriptors, trust, resolution context, registry and runtime providers | [Placeholders](../placeholders/index.md) |
| Prompts | `Prompts.Domain`, `Prompts.Ports` | Prompt definitions, validation, expansion errors, catalog | [Prompt catalog](../prompts/index.md) |
| Skills | `Skills.Domain`, `Skills.Ports`, `Skills.Markdown` | Skill definitions, catalog, per-run activation, `SKILL.md` codec | [Skills](../skills/index.md) |
| Billing | `Billing.Domain`, `Billing.Ports` | Budgets, pricing, usage ledger, reservations, analytics report | [Billing and pricing](billing-and-pricing.md) |
| Generation | `Generation.Domain`, `Generation.Ports`, `Generation.Download` | Image, video, speech, voice design, voice cloning and avatar contracts; async jobs; safe media download | [Generation](generation.md) |
| Memory | `Memory.Domain`, `Memory.Ports` | Memory records, governance, ranking and search policies, backends, audit | [Budgets, Memory & Identity](budgets-memory-identity.md) |
| Identity | `Identity.Domain`, `Identity.Ports`, `Identity.Authentication`, `Identity.Authorization`, `Identity.Auditing`, `Identity.Configuration` | Roles, permissions, accounts, tenants, sessions, MFA, audit, tenant and global settings | [Budgets, Memory & Identity](budgets-memory-identity.md) |
| Modules | `Modules.Domain`, `Modules.Ports` | `ModuleDescriptor`, enablement, config values, backend bindings, activation handlers | [Ports & Store Interfaces](ports-and-interfaces.md), [Modules](../modules/index.md) |
| Providers | `Providers.Domain`, `Providers.Ports` | Chat and embedding factories and providers, model catalog, pricing provider, provider store | [Ports & Store Interfaces](ports-and-interfaces.md), [Providers](../providers/index.md) |
| Retrieval | `Retrieval.Domain`, `Retrieval.Ports` | RAG catalog, policies, chunking, hybrid search, vector and graph stores, previews | [Ports & Store Interfaces](ports-and-interfaces.md), [RAG](../rag/index.md) |
| Documents | `Documents.Domain`, `Documents.Ports` | Document model, extractor, parser and OCR ports | [Ports & Store Interfaces](ports-and-interfaces.md), [Documents and OCR](../documents/index.md) |
| Integrations | `Integrations.Domain`, `Integrations.Ports`, `Integrations.Mcp` | API tool and MCP server records, management service, MCP client contract | [Ports & Store Interfaces](ports-and-interfaces.md) |
| Secrets | `Secrets.Domain`, `Secrets.Ports` | Encrypted value, secret store, encryption service, plaintext-secret detector | [Security](../security/index.md) |
| Scheduling | `Scheduling.Ports` | `IScheduledTrigger` (tenant-scoped fixed-interval work for enabled modules), `IDailyScheduledTrigger` (daily work at a time of the tenant's zone) | [Ports & Store Interfaces](ports-and-interfaces.md) |
| Observability | `Observability.Domain`, `Observability.Ports` | `LariSystemStatus`, `ILariStatusService` | [API reference](../api/index.md#platform-status-apilaristatus) |
| Background actions | `BackgroundActions.Domain`, `BackgroundActions.Ports` | Durable actions of background tools: states, transitions, limits, store | [Background tools](../runtime/background-tools.md) |
| Guardrails | `Guardrails.Domain`, `Guardrails.Ports` | Findings, decisions, layered policy, evaluator, decision-model and classifier ports | [Guardrails](../security/guardrails.md) |
| Evaluation | `Evaluation.Domain`, `Evaluation.Ports` | Cases, results, ratings, dashboard; run driver, judge and store | [Evaluation engine](../runtime/evaluation.md) |
| User media | `UserMedia.Domain`, `UserMedia.Ports` | Media records and references, content reader, image analysis and source ports | [User media](../storage/user-media.md) |
| Webhooks | `Webhooks` | Subscriptions, deliveries, store, retry policy, signer and receiver | [API: webhooks](../api/index.md#admin--webhooks-apiadminwebhooks) |
| Privacy | `Privacy` | `IDataSubjectEraser` and the erasure request and result | [Budgets, Memory & Identity](budgets-memory-identity.md) |
| Status | `Status.Domain`, `Status.Ports` | Attention items and storage statistics of the System status screen | [API reference](../api/index.md#platform-status-apilaristatus) |
| Paging | `Paging` | `KeysetCursorToken`, the keyset cursor of list pages | [Ports & Store Interfaces](ports-and-interfaces.md) |
| Shared | `Shared.Errors`, `Shared.Concurrency`, `Shared.Http`, `Shared.Idempotency`, `Shared.Configuration` | `LariException`, `LariErrorCategory`, `IDistributedLockService`, `IClaimReplayStore`, the bounded outbound HTTP helper `OutboundHttp`, `StableIdempotencyKey` | [Budgets, Memory & Identity](budgets-memory-identity.md#error-handling) |

## Pages in this section

- [Agents & Runs](agents-and-runs.md) — `AgentDefinition`, `AgentRun`, run
  events, chat sessions
- [Tools, Hooks & Placeholders](tools-hooks-placeholders.md) — tool
  descriptors, invocation contracts, hook definitions, placeholder domain type
- [Budgets, Memory & Identity](budgets-memory-identity.md) — durable memory,
  auth/identity domain, tenant settings, error handling, generation spend
- [Billing and pricing](billing-and-pricing.md) — model, embedding and
  generation pricing, budgets and reservations, the usage ledger and the
  analytics report
- [Generation](generation.md) — image, video, speech, voice design, voice
  cloning and avatar contracts, async jobs and the safe media downloader
- [Skills](../skills/index.md) — `SkillDefinition`, agent bindings, catalog
  persistence, and runtime activation
- [Prompt catalog](../prompts/index.md) — reusable prompt definitions,
  tenant overrides, composition, and activation seeds
- [Placeholders](../placeholders/index.md) — `${{name}}` substitution, trust
  boundary and the admin API
- [Ports & Store Interfaces](ports-and-interfaces.md) — every port
  (`I*Store`, `I*Service`, `I*Registry`) Core defines, plus RAG catalog,
  integration, and document-processing types

## See also

- [Runtime](../runtime/index.md) — the default implementation of
  `IAgentRuntime` and the other Core ports documented here
- [Storage](../storage/index.md) — `IObjectStorage` and the storage
  capability, which sits beside Core rather than inside it (it has its own
  minimal contracts in `Lari.AI.Storage`, not `Lari.AI.Core`)
- [Modules](../modules/index.md) — how `ModuleDescriptor`/`IModuleRegistry` gate
  every optional provider, storage, and vector-search package
- [Persistence](../persistence/index.md) — which store interfaces from [Ports &
  Store Interfaces](ports-and-interfaces.md) each persistence adapter
  (MongoDB, PostgreSQL, Redis, Qdrant, Neo4j) implements
- [API Reference](../api/index.md) — the HTTP surface that exposes these domain
  types to clients
