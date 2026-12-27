← [Web host](index.md) · [Documentation home](../README.md)

# ASP.NET Core host API

Lari.AI.Extensions.Web provides opt-in generic MVC controllers for login, registration, MFA, tenant switching, user and agent administration, settings, budgets, memory policies, tenant catalog/access, module discovery and administration, storage preferences, prompts, placeholders, skills, RAG collection/document administration, host-global embedding pricing, tenant-scoped API tool and MCP server administration, caller budget status, tenant-scoped secrets, external OAuth sign-in, agent discovery/execution, sessions, file uploads, tool approvals and CLI agent approvals. It also provides the authenticated SignalR run hub, the bearer authentication handler, module-gate exception mapping, generic health probes, and generic rate-limit policies. These endpoints use Core contracts and Runtime services; the host supplies implementations, configuration, authorization policy and durable storage.

## Register generic API controllers

Use the shared HTTP composition when the host exposes the generic Lari.AI API. It registers the generic controller assembly, SignalR run hub, module-gate exception handler, ProblemDetails service, and self/readiness health check. The host can use the lower-level methods when it needs a different surface.

    builder.Services.AddLariWebApi();

The host must register the service implementations required by every controller it exposes. The main contracts are:

- Identity and tenant administration: ILariAuthenticationService, ISystemSettingsStore, ITenantStore, IGlobalSystemSettingsStore, ITenantMembershipStore, IUserPreferencesStore, IUserAccessStore, ISecurityAuditStore, IExternalSignInCodeStore.
- General admin and budget: IUsageAnalyticsService, IBudgetStore, IBudgetProgressService, IBudgetService.
- Integrations: IIntegrationCatalogStore, IIntegrationManagementService, ManagedToolInvoker.
- Memory and retrieval: IMemoryPolicyStore, IMemoryAuditStore, IMemoryRankingPolicyStore, IMemoryPolicyTemplateStore, IRagPolicyStore, IRagCatalogStore, IRagManagementService.
- Modules and storage: IModuleRegistry, IModuleEnablementStore, IModuleConfigStore, ICapabilityBackendBindingStore, IStoragePreferenceStore, IStorageProviderRegistry.
- Catalogs: IPromptCatalog, IPlaceholderRegistry, applicable IRuntimePlaceholderProvider services, ISkillCatalog, ISkillMarkdownCodec.
- Documents: IDocumentContentExtractor, IImportDocumentsService, IRagImportSettingsStore, IRagDocumentPreviewService; for source downloads also IRagSourceSettingsStore and IRagSourceFileStore.
- Agent execution: IAgentRegistry, IToolRegistry, IChatClientProvider, IAgentRuntime, IAgentRunOrchestrator, IRunStore, IRunEventBus, IAgentRunEventStore, IChatSessionStore, IChatMessageStore, IRunCancellationStore and IAgentFileStore.
- Optional agent features: `CliExecutionCatalog` (the execution-options and provider-catalog routes answer an empty list without it), `ICliApprovalStore` and `IRunArtifactStore` (the CLI approval and artifact routes answer `404` without them) and `HookCommandAllowlist` (command hooks on agents; `GET /api/admin/hook-commands` reports `allowed: false` without it).

The metrics scrape endpoint is not part of this package: the reference host `Lari.AI.Api` maps it when `Lari:Observability:Metrics:Scrape:Enabled` is set (see [API reference](../api/index.md#metrics-scrape-endpoint)).

ModuleAgentCustomizationService is optional; its controller uses the Runtime default when omitted. Register authentication/authorization, CORS and rate-limit services before building the app. Then call `UseLariWebApi()` to apply the shared middleware and map the generic endpoints:

    var app = builder.Build();
    app.UseLariWebApi();

The method orders authentication and authorization before rate limiting. Pass `enableHttpsRedirection: true` only when the app process has an HTTPS listener; TLS termination at an ingress does not enable it.

## Authentication, tenant and rate-limit ownership

The Web package includes `LariBearerAuthenticationHandler`, which asks `ILariAuthenticationService` to validate a bearer token and copies user, tenant, role and permission data into claims. The host registers that handler under `LariBearerAuthenticationHandler.SchemeName`, supplies `ILariAuthenticationService`, chooses its default scheme, and owns any alternative session scheme, credential delivery, OAuth callback origins, tenant-resolution policy, CORS and durable identity stores. Issue `LariClaimTypes.TenantId` and `ClaimTypes.NameIdentifier` from the authenticated identity source. Administrative controllers require `LariRoles.Administrator`, except tenant catalog/access operations which use the named `TenantCatalogManage` policy and Core permission `LariPermissions.TenantsManage`.

Login and MFA verification use `LariRateLimitPolicyNames.AuthPolicy`. `AddLariCoreRateLimiting()` registers the generic policies and `Retry-After` response (10 auth requests/minute per IP, 30 run creations/minute, 10 uploads/minute and 5 RAG descriptions/minute per tenant/user). The overload that takes `IConfiguration` reads `Lari:RateLimiting:*` ([keys](index.md#configuration)). A host can add policies through its optional configuration callback. `UseLariWebApi()` applies rate limiting after authentication and authorization so authenticated requests use tenant/user claims and anonymous callers do not consume those partitions before receiving `401`.

The host should provide both tenant and user claims. Every tenant-scoped controller answers `401` when the tenant claim is absent (`[RequireTenantClaim]`; there is no `default` tenant fallback, and the sign-in and tenant-switching controllers are the only exceptions); run/session user IDs can fall back to an empty string and uploads to anonymous. GET /api/lari/budgets/status is stricter and returns 401 when tenant or user identity is missing. Validate the claim behavior of each enabled controller in host-level HTTP tests.

Bootstrap is public by design. Configure `Authentication:TenantBootstrapAllowlist` when first-admin creation must be restricted. In the current controller the first tenant and global first-tenant setting may be created before the allowlist is checked; a rejected bootstrap request against a fresh host can therefore still reserve the tenant ID. The allowlist rejects account creation but does not roll back that initialization. The host should choose and document how registration, MFA, session revocation and tenant switching map to its authentication provider.

## External OAuth and secrets

For Google/GitHub sign-in, the host opts into AddLariExternalProviders(configuration). It registers only providers with both client ID and secret, plus a short-lived external cookie. The host owns credential delivery, default bearer/session scheme, HTTPS, callback-domain allowlists and production cookie policy. Set Frontend:BaseUrl to the trusted frontend origin. IExternalSignInCodeStore must be durable/shared when the API scales across replicas; the two-minute handoff code is hashed, single-use and exchanged for the host's Lari.AI session.

Secrets are scoped by the authenticated LariClaimTypes.TenantId (falling back to tenant `default` when the claim is missing, like the other controllers) and require the `lari.secrets.manage` permission. Persist them with a durable ISecretStore and register an ISecretEncryptionService backed by a managed key. The controller returns key names only and encrypts writes before persistence.

## Managed API tools and MCP servers

The routes under /api/admin/integrations require Administrator and use the tenant claim. The host registers IIntegrationCatalogStore, IIntegrationManagementService (Runtime DefaultIntegrationManagementService), ManagedToolInvoker and outbound HttpClient support through AddHttpClient(). For durable/shared records, use the MongoDB.Integrations or Redis adapter; the Runtime in-memory store is suitable only for local development and loses changes on restart.

Register McpCommandAllowlist from Integrations:Mcp:AllowedCommands. Its default is empty, so no MCP process is allowed until the host explicitly lists trusted executables. The host controls which commands can start, their runtime isolation and the credentials/environment passed to them. Do not treat administrator access to this route as a substitute for process isolation.

Remote MCP servers (`http`, `sse`) are off until the operator lists their hosts in `Lari:Runtime:Mcp:AllowedHosts` (plus `AllowInsecureLoopback` for a local server); `AddLariCoreToolingServices()` and `AddLariCoreIntegrationManagementServices()` register the `McpRemoteClientFactory` that reads these keys, and a host that constructs `ManagedToolInvoker` or `DefaultIntegrationManagementService` itself passes its own (without one, a remote server is refused). See [MCP servers](../runtime/mcp-servers.md).

API tool authentication, MCP environment references and the bearer or API key header of a remote MCP server name tenant secrets by key. `IntegrationSecrets` (reads the secret store and the encryption service) and `IntegrationCredentialMigrator` (moves credentials that older definitions kept as header or environment values into secrets on first read) are registered by `AddLariCoreToolingServices()` and `AddLariCoreIntegrationManagementServices()`; without a registered `ISecretStore` and `ISecretEncryptionService`, a reference is refused with `400` and a legacy credential stays in place, flagged. API tool headers and MCP environment variables are masked in responses. Runtime update logic recognizes unchanged masked values and preserves the stored secret. The controller currently falls back to tenant ID “default” when LariClaimTypes.TenantId is missing; test tenant A/B isolation and the missing-claim case. AddLariApiControllers() discovers the controller but does not register any of these stores/services, HttpClient, authentication or process allowlist.

## Web and SignalR composition

`AddLariWebApi()` composes `AddLariApiControllers()`, `AddLariRunHub()`, `AddLariHealthChecks()`, `AddExceptionHandler<ModuleNotEnabledExceptionHandler>()`, and `AddProblemDetails()`. `UseLariWebApi()` applies exception handling, CORS, optional HTTPS redirection, authentication, authorization and rate limiting in a shared order, then calls `MapLariWebApiEndpoints()`. The map method registers generic controllers, `/api/lari/status`, `/hubs/lari/runs`, and anonymous `/health`, `/health/ready`, and `/health/live` probes once. Readiness selects checks tagged `ready`; liveness runs no dependency checks. The lower-level registration and map methods remain available when an app needs a different surface. The host still supplies authentication/authorization services, CORS and rate-limit configuration, stores, and module services. For in-memory agent/run/session/message/placeholder/secret defaults, Runtime provides `AddLariInMemoryRuntimeStores()`; `AddLariInMemoryRagCatalogStore()` provides the RAG catalog fallback. Both use `TryAdd` and leave MongoDB/Redis selection to the host. `AddPrompts()` already provides the in-memory prompt catalog fallback. `AddLariWeb()` remains a separate opt-in registration for in-memory module/status/provider/pricing services.

`AddLariHealthChecks()` adds only the always-healthy `self` check tagged
`ready`. `/health` runs every check that is tagged `ready` or not tagged
`status`, `/health/ready` runs checks tagged `ready`, and `/health/live` runs
none. A check tagged `status` only is a probe of the System status screen: the
background publisher of `AddLariSystemStatus(configuration)` runs it every
`System:Status:ProbePeriodSeconds`, and an anonymous request to `/health` skips
it, so it cannot be used to make the host call its dependencies. The package
does not probe databases, caches, model providers or other dependencies
automatically; register dependency checks explicitly and tag the ones that
should gate readiness. A host that maps the System status controller calls
`AddLariSystemStatus(configuration)` after `AddLariWebApi()` (it registers the
status service, the probe tracker and the contributors; the host supplies the
run and background action stores they read).

The chat frontend connects to /hubs/lari/runs. Apply the same authentication, tenant claim and CORS policy as the HTTP API. SubscribeRun(runId, afterSequence) replays durable event history and then follows the live event bus; ApproveTool, RejectTool and ResumeRun enforce the tenant and owner-or-admin boundary. The host registers the stores, runtime and event bus; AddLariRunHub() configures SignalR and the shared JSON protocol only.

AddLariWeb() registers an in-memory IModuleRegistry fallback but does not register a tenant enablement store or call AddLariApiControllers(). Use durable stores when tenant settings must survive restarts. Module parameter routes additionally need IModuleConfigStore; backend-binding routes need ICapabilityBackendBindingStore; activation hooks need IModuleActivationService. Storage preference routes need IStoragePreferenceStore, IStorageProviderRegistry and IModuleRegistry. AddLariStorage() supplies an in-memory preference-store fallback.

## Endpoint contract

| Method | Route | Access | Behavior |
|---|---|---|---|
| GET | /api/lari/status | Mixed | Signed in: `LariSystemStatus` (version, host-wide agent/tool/provider counts, RAG flag, registered modules). Anonymous: only `{"status":"up"}`. Mapped by `MapLariStatus()`. |
| POST | /api/lari/mcp | Personal access token with `lari.runs.execute`; off by default | MCP server over the caller's agents; see [Agents over MCP and A2A](agent-protocols.md). |
| GET / POST | /api/lari/a2a/agents/{agentId}/.well-known/agent-card.json, /api/lari/a2a/agents/{agentId} | Personal access token with `lari.runs.execute`; off by default | A2A 1.0 agent card and JSON-RPC interface of one agent; see [Agents over MCP and A2A](agent-protocols.md). |
| GET | /health, /health/ready, /health/live | Anonymous | Every check that is `ready` or not `status`-only, checks tagged `ready`, and no checks. |
| GET | /api/modules/enabled | Authenticated user | Lists registered modules enabled for the caller's tenant. |
| GET / PUT | /api/admin/modules, /api/admin/modules/{name} | Administrator | Lists modules and changes tenant enablement; core and required-category rules can reject a change. |
| GET | /api/admin/modules/{name}/parameters | Administrator | Lists declared settings and resolved values; secrets are masked. |
| PUT | /api/admin/modules/{name}/parameters/{parameterName} | Administrator | Saves an allowed setting; rejects unknown, read-only or host-pinned values (all storage module parameters are read-only: 409). |
| GET / PUT | /api/admin/modules/active-vector-store | Administrator | Lists available vector stores and selects the tenant's active store. |
| GET | /api/admin/modules/backend-bindings | Administrator | Lists tenant capability bindings and wired storage candidates. |
| PUT | /api/admin/modules/backend-bindings/{category}/{capability} | Administrator | Binds a capability to a wired module in the requested category. |
| GET | /api/admin/storage/preferences | Administrator | Lists storage-provider overrides for the caller tenant. |
| GET | /api/admin/storage/preferences/usages | Administrator | Lists the usages the host registers, with the provider each resolves to by default and the provider layout. |
| GET | /api/admin/storage/preferences/layout | Administrator | Effective base path, tenant-folder state and store check per object provider (read-only). |
| GET / PUT / DELETE | /api/admin/storage/preferences/{usage} | Administrator | Reads, sets or removes a tenant storage-provider override. |
| GET / POST | /api/admin/prompts | Administrator | Lists or creates tenant prompts. |
| GET / PUT / DELETE | /api/admin/prompts/{key} | Administrator | Reads, updates or removes a tenant prompt. |
| GET / POST / PUT / DELETE | /api/admin/placeholders and /api/admin/placeholders/{name} | Administrator | Manages tenant placeholders; system/runtime placeholders are read-only. |
| GET | /api/admin/placeholders/reserved-names and /api/admin/placeholders/catalog | Administrator | Lists reserved names and the registered, system and resolvable runtime placeholder catalog. |
| GET / POST | /api/admin/skills | Administrator | Lists or creates tenant skills. |
| GET / PUT / DELETE | /api/admin/skills/{key} | Administrator | Reads, updates or removes a tenant skill. |
| GET | /api/admin/skills/{key}/export | Administrator | Exports one skill as SKILL.md. |
| POST | /api/admin/skills/import | Administrator | Imports SKILL.md files and returns per-file results. |
| GET / POST | /api/admin/memory/policies | Administrator | Lists or creates tenant memory-policy templates. |
| GET / PUT / DELETE | /api/admin/memory/policies/{policyId} | Administrator | Reads, updates or removes one template. |
| POST | /api/lari/knowledge/sources/lookup | Signed in | Which of the given documents the caller can download. |
| GET | /api/lari/knowledge/documents/{documentId}/source | Signed in, with access to the collection | Downloads a source file; the same 404 for every refusal. |
| GET / PUT | /api/admin/rag/source-settings | Administrator | Reads or sets whether the tenant allows source downloads. |
| PUT | /api/admin/rag/documents/{documentId}/source-access | Administrator | Makes a document reference only, or follow the tenant. |
| GET / POST | /api/admin/rag/policies | Administrator | Lists or creates tenant RAG policy templates. |
| GET / PUT / DELETE | /api/admin/rag/policies/{policyId} | Administrator | Reads, updates or removes one template. |
| GET / POST | /api/admin/rag/collections | Administrator | Lists or creates tenant collections. |
| PUT / DELETE | /api/admin/rag/collections/{collectionId} | Administrator | Updates or removes a tenant collection. Changing the embedding module or model of a collection that has documents answers 409 with code `rag_embedding_change_refused`. |
| GET / POST | /api/admin/rag/collections/{collectionId}/documents | Administrator | Lists documents or adds text after checking collection ownership. |
| PUT / DELETE | /api/admin/rag/documents/{documentId} | Administrator | Updates or removes a tenant document. |
| POST | /api/admin/rag/documents/{documentId}/retry | Administrator | Puts a `Failed` document back to `Processing` so the ingestion recovery worker indexes it again; `409` when the document is not `Failed`. |
| POST | /api/admin/rag/collections/{collectionId}/documents/upload | Administrator | Extracts and indexes one upload; request limit is 25 MiB. |
| POST | /api/admin/rag/collections/{collectionId}/documents/preview | Administrator; lari-fileupload policy | Previews extracted/indexing content; request limit is 25 MiB. |
| POST | /api/admin/rag/previews/{previewId}/description | Administrator; lari-rag-description policy | Generates a suggested collection description. |
| POST | /api/admin/rag/collections/{collectionId}/import | Administrator | Imports a batch; request limit is 300 MiB. |
| GET / PUT | /api/admin/rag/import-settings | Administrator | Reads or updates import settings for the tenant. |
| POST | /api/admin/rag/collections/{collectionId}/search | Administrator | Searches a tenant collection. |
| GET / POST / PUT / DELETE | /api/admin/integrations/api-tools and /api/admin/integrations/api-tools/{toolId:guid} | Administrator | Manages tenant API tools (including the optional `annotation` activity label: omitted or `null` on update keeps it, an empty string clears it); headers are masked in responses. |
| POST | /api/admin/integrations/api-tools/{toolId:guid}/test | Administrator | Invokes a configured API tool with test arguments. |
| GET / POST / PUT / DELETE | /api/admin/integrations/mcp-servers and /api/admin/integrations/mcp-servers/{serverId:guid} | Administrator | Manages tenant MCP servers (`stdio`, `http`, `sse`); environment variables are masked. |
| POST | /api/admin/integrations/mcp-servers/{serverId:guid}/discover | Administrator | Discovers tools through the configured process allowlist (`stdio`) or the operator host policy (`http`, `sse`). |
| PUT | /api/admin/integrations/mcp-servers/{serverId:guid}/tools/{exposedToolName} | Administrator | Updates enablement, risk, approval, permissions and the optional `annotation` activity label for a discovered tool (omitted or `null` keeps the stored label, an empty string clears it). |
| GET / POST | /api/admin/pricing/overrides, /api/admin/embedding-pricing/overrides | Administrator | Lists or creates host-wide price overrides. The first route takes any model kind and every price dimension (chat, embedding, image, speech, video...) with a required note; the second is the older embedding-only route over the same store. Changes are audited. |
| GET / PUT / DELETE | /api/admin/pricing/overrides/{id}, /api/admin/embedding-pricing/overrides/{id} | Administrator | Reads, updates or removes one override (DELETE reverts the model to its table price). |
| GET | /api/admin/pricing/overview | Administrator | One row per model that has a price anywhere or is used by an agent of the caller's tenant: the effective price and its source (`override`, `host-config`, `provider`, `catalog`, `unknown`), the table price it overrides, override metadata and the agents using it. Feeds the Pricing screen; see the [API reference](../api/index.md#admin--pricing-overview-and-overrides-apiadminpricing). |
| GET | /api/admin/pricing/catalog, /api/admin/pricing/catalog/{provider} | Administrator | Read-only bundled public price catalog: freshness per provider file and the entries of one provider. |
| GET | /api/admin/pricing/effective | Administrator | Read-only effective price of each catalog chat and embedding model and its source (`override`, `provider`, `catalog`, `unknown`); see the [API reference](../api/index.md#effective-prices-apiadminpricingeffective). |
| GET / POST | /api/lari/cli-approvals and /api/lari/cli-approvals/{id}/approve, /reject, /revoke | Authenticated user (members decide on their own requests, administrators on the tenant's) | Lists and decides durable CLI-agent approvals; every decision is audited. |
| GET / DELETE | /api/lari/memories | Authenticated user | Lists or erases the caller's long-term memories (`?userId=` for administrators). |
| GET | /api/lari/memories/browse | Administrator | Lists the live memories of the whole tenant with filters (user, agent, session, run, category, tier, text, dates), each memory with its category and tiers and paging. |
| DELETE / POST | /api/lari/memories/{memoryId} and /api/lari/memories/delete | Authenticated user (own memories) or Administrator (any memory of the tenant) | Deletes one memory, or up to 100 by id, from every backend. |
| GET / POST | /api/lari/approvals/background, /api/lari/approvals/background/{actionId} and /approve, /deny, /cancel | Authenticated user (own actions) or Administrator (tenant); `lari.tools.privileged` to approve a privileged tool | Lists, reads and decides the durable actions of background tools. Approving clears the action for the background executor; it does not resume a run. Deny needs a reason. See [Background tools](../runtime/background-tools.md). |
| GET | /api/lari/approvals/pending and /api/lari/approvals/history | Authenticated user (own runs) or Administrator (tenant) | Read-only approvals inbox: waiting tool calls and decisions taken. Decisions use `POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve` and `/reject`. |
| GET | /api/admin/graph/summary, /api/admin/graph/entities, /api/admin/graph/entities/{id} | Administrator | Read-only explorer of the RAG document graph of the tenant (counts, entity search, neighbors and sources). |
| GET | /api/lari/chat/limits | Authenticated user | The limits of one chat message (`inlineInputCharacters`, `maxInputCharacters`, `previewCharacters`), read once by the chat screen before the first send. |
| GET | /api/lari/budgets/status | Authenticated user | Evaluates the caller's active tenant/user budgets (optional `agentId` query parameter adds the budgets of that agent); returns 401 without either claim, 400 for an `agentId` that is not a GUID. |
| GET | /api/admin/tenants | TenantCatalogManage policy | Lists tenants and tenant mode/first-tenant settings; every tenant carries `userCount` (active members, one grouped count). |
| GET | /api/admin/tenants/{tenantId} | TenantCatalogManage policy | One tenant with its `userCount`; `404` when unknown or deleted. |
| PUT | /api/admin/tenants/mode | TenantCatalogManage policy | Changes single-/multi-tenant mode after the first active tenant exists. |
| POST | /api/admin/tenants | TenantCatalogManage policy | Creates a normalized tenant and provisions the creator when possible. |
| PUT / DELETE | /api/admin/tenants/{tenantId} | TenantCatalogManage policy | Updates or soft-deletes a tenant; store rules protect the first tenant. |
| GET / PUT | /api/admin/tenants/{tenantId}/access and /api/admin/tenants/{tenantId}/access/{userId} | TenantCatalogManage plus caller tenant | Reads or grants access to another tenant and records audit. |
| GET | /api/admin/secrets | Administrator | Lists key names for the current tenant; encrypted values are never returned. |
| POST | /api/admin/secrets | Administrator | Encrypts and stores a non-empty secret for the current tenant. |
| DELETE | /api/admin/secrets/{key} | Administrator | Deletes one tenant secret and returns 404 when absent. |
| GET | /api/auth/external/{provider} | Anonymous | Starts configured Google/GitHub OAuth for a resolved active tenant. |
| GET | /api/auth/external/complete/{provider} | External cookie | Validates the provider identity and tenant, then redirects with a short-lived code. |
| POST | /api/auth/external/exchange | Anonymous | Redeems the hashed one-time code and issues a host session. |
| GET | /api/auth/status | Anonymous | Reports bootstrap, registration and configured external providers without exposing credentials. |
| POST | /api/auth/bootstrap | Anonymous | Creates the first tenant and administrator once. |
| POST | /api/auth/password/forgot | Anonymous | Sends a reset token when the host registers a notifier. |
| POST | /api/auth/password/reset | Anonymous | Sets a password with a single-use reset token. |
| POST | /api/auth/register | Anonymous | Creates an account only when tenant self-registration and password registration are enabled. |
| POST | /api/auth/login and /api/auth/mfa/verify | Anonymous; lari-auth policy | Authenticates or verifies MFA; tenant validation occurs before credentials are checked. |
| POST | /api/auth/mfa/enroll, /api/auth/mfa/enroll/confirm, /api/auth/mfa/replace, /api/auth/mfa/disable | Authenticated user | Enrolls, confirms, moves to another device or disables MFA for the claim-derived tenant/user. |
| GET | /api/auth/me, /api/auth/roles, /api/auth/tenants | Authenticated user | Returns profile, roles or memberships. |
| GET / PUT | /api/auth/me/preferences | Authenticated user | Reads or replaces the caller's display preferences for the claim-derived tenant and user (whitelisted keys and values, 4 KB limit); 501 when the host registers no `IUserPreferencesStore`. |
| POST | /api/auth/switch-tenant | Authenticated user with active membership | Issues a session for the selected tenant and revokes the prior tenant session (not when the target is the current tenant: nothing is left, so the current token stays valid). |
| GET / POST | /api/auth/profiles | Administrator | Lists or registers user profiles for the current tenant. |
| POST | /api/auth/logout | Authenticated user | Signs out the current session. |
| POST | /api/auth/logout-all | Authenticated user | Signs out every session of the caller in the current tenant. |
| GET / PUT | /api/admin/settings and /api/admin/context-settings | Administrator | Reads or updates tenant settings and context assembly controls. |
| GET / PUT | /api/admin/presentation-settings | Administrator | Reads or replaces the tenant locale, currency and time zone; invalid values return a 400 problem. |
| GET / PUT | /api/admin/users and /api/admin/users/{userId} | Administrator | Lists profiles or updates a user's role/permission access. |
| GET / POST | /api/admin/agents | Administrator | Lists or creates tenant agents; the list also carries the host-defined (system-shared) agents with `origin`, `isCustomized`, `customizedFields` and `hostDefault`. Agents carry an optional `hooks` list (all action types; command hooks return `403` for a tenant not in `Runtime:Hooks:CommandHookTenants`); see the [API reference](../api/index.md#hooks-on-an-agent). |
| PUT / DELETE | /api/admin/agents/{agentId:guid} | Administrator | Updates or removes a tenant agent. `hooks` omitted keeps the stored hooks, `[]` clears them. `PUT` on a host-defined agent saves a per-tenant override (the shared definition is never rewritten); `DELETE` on one is `409` (disable it instead). |
| DELETE | /api/admin/agents/{agentId:guid}/override | Administrator | Reset to default: removes the tenant's override of a host-defined agent (`204`; `404` when not customized; `409` for an agent created in the tenant). Audited as `AgentOverrideReset`. See [Host-defined agents](../api/index.md#host-defined-agents-and-overrides). |
| GET | /api/admin/agent-limits | Administrator | Ceilings of an agent definition and the default run limits. |
| GET / PUT | /api/admin/run-limits | Administrator | Run limits of the organization's agents (tool calls, time, cost, delegation, tools, skills, retries, instruction size). |
| POST | /api/admin/agents/{agentId:guid}/draft-test | Administrator | Keeps an unsaved edit of an agent for a test run. |
| GET | /api/admin/agent-references | Administrator | Names of what an agent may point to. |
| GET | /api/admin/agents/{agentId:guid}/versions | Administrator | Saved versions of a tenant agent. |
| POST | /api/admin/agents/{agentId:guid}/versions/{versionId:guid}/restore | Administrator | Saves an earlier version as the newest one. |
| GET | /api/admin/hook-commands | Administrator | Whether command hooks can be authored for the tenant and the registered command ids (ids only, never command text). |
| POST | /api/admin/agents/{agentId}/reset | Administrator | Resets an agent to its registered module default. |
| GET | /api/admin/agent-providers and /api/admin/tools | Administrator | Lists configured providers and tools exposed by this host. `agent-providers` accepts the optional `executionKind` (`lari`, `claude-code`, `codex`, `opencode`) and `executionProfileId` filters; a call with `executionKind` answers with the header `X-Lari-Catalog-Version: 2` (see the [API reference](../api/index.md#get-apiadminagent-providers)). |
| GET | /api/admin/agent-execution-options | Administrator | Lists CLI execution profiles and connections enabled for the tenant (ids and models only); empty when CLI agents are disabled. See [CLI agents](../runtime/cli-agents.md#api). |
| GET / POST | /api/admin/budgets | Administrator | Lists or creates tenant budgets. |
| PUT / DELETE | /api/admin/budgets/{budgetId} | Administrator | Updates or removes a tenant budget. |
| GET | /api/admin/budgets/progress | Administrator | Returns budget/usage progress for the tenant. |
| GET / PUT | /api/admin/memory-policy and /api/admin/memory/ranking-policy | Administrator | Reads or updates tenant memory behavior (including the embedding of the vector tier) and ranking settings; the ranking policy answers with the settings the search really uses on this host. |
| GET | /api/admin/memory/embedding/status | Administrator | Embedding in use, pending change, current run with progress and the vector queue. |
| POST | /api/admin/memory/embedding/reindex | Administrator | Starts a re-embedding or a backfill of the memory vectors (`202`). |
| POST | /api/admin/memory/embedding/reindex/cancel | Administrator | Cancels the active re-embedding or backfill. |
| GET | /api/admin/memory/embedding/jobs | Administrator | Lists the vector jobs of the tenant. |
| POST | /api/admin/memory/embedding/jobs/requeue | Administrator | Puts failed and dead vector jobs back to pending. |
| GET | /api/admin/memory-policy/audit | Administrator | Lists tenant memory write, search and delete audit entries; accepts an optional user filter and caps the result at 500. |
| GET | /api/admin/analytics/usage | Administrator | Returns tenant usage analytics (`source=auto` or `raw`). |
| GET | /api/admin/analytics/usage/runs | Administrator | Returns the cost run by run (model and media), plus what belongs to no run, to reconcile the report with the run list (31 days at most). The sums are in one currency (`currency`); prices in other currencies are listed apart (`otherCurrencies`). |
| GET | /api/admin/analytics/usage/rollups | Administrator | Returns the state of the daily usage rollups. |
| POST | /api/admin/analytics/usage/rollups/recompute | Administrator | Marks rolled days dirty so the job rebuilds them from the raw rows. |
| POST | /api/admin/analytics/usage/reprice | Administrator | Reprices the token rows of an interval at today's prices (dry run supported), audited. |
| GET | /api/admin/security-audit | Administrator | Returns the tenant security audit trail. |
| GET | /api/lari/agents | Authenticated user with RunsExecute permission or Administrator | Lists agents available to the caller; the default agent carries `resolvedProvider` (the provider and model the chat will use for the tenant: pinned, automatic or none). |
| GET | /api/lari/runs | Authenticated user | Lists the caller's own runs, delegated children included, with optional filters (`agentId`, `agentName`, `state`, `from`, `to`, `q`, `sessionId`, `provider`, `model`, `brandId`, `includeChildren`, `sort`, `count`) and keyset paging (`limit` 1–100, default 50; `cursor` and `nextCursor`; no `offset`). See [the API reference](../api/index.md#get-apilariruns). |
| GET | /api/admin/runs and /api/admin/runs/filters | Administrator with `lari.runs.read_all` | The same list across the users of the tenant (plus `userId`, one audit entry per request), and the agents and users that fill its filter controls. |
| POST | /api/lari/runs | Authenticated user with RunsExecute permission or Administrator | Starts an agent run for the claim-derived tenant/user. |
| POST | /api/lari/runs/{runId}/cancel | Owner or administrator | Requests cancellation of an active run. |
| GET | /api/lari/runs/{runId}/events | Owner or administrator | Lists durable run events after a sequence number. |
| GET | /api/lari/runs/{runId}/artifacts and /api/lari/runs/{runId}/artifacts/{fileId} | Owner or administrator | Lists the files a CLI run handed back and streams one of them as a `text/plain` attachment; `404` when the run is not accessible or the host registered no artifact store. |
| GET / POST | /api/lari/sessions | Authenticated user | Lists sessions, or creates one (`201 Created` with a `Location` header) in the tenant/user scope. |
| GET | /api/lari/sessions/{id}/history and /api/lari/sessions/{id}/history/events | Authenticated user | Reads session messages (optionally `after={cursor}&limit=`) or event history. |
| POST | /api/lari/sessions/{id}/history/discard | Authenticated user (session owner) | Discards an answer, or a turn and everything after it (`{ "messageId" }` or `{ "runId" }`); `409` while the conversation is answering. |
| GET | /api/lari/sessions/{id}/active-run | Authenticated user (session owner) | The run answering the conversation (`{ runId, state, input, createdAt }`), or `204` when there is none. |
| GET | /api/lari/sessions/{id}/large-inputs/{fileId} | Authenticated user (session owner) | The saved text of a chat message that was too long for the model (line endings normalized, very long lines wrapped), with `modifiedSinceSent` when the file changed after it was sent; `404` with `code: "large_input_not_found"` once it expired ([Long input as a file](../runtime/long-chat-input.md)). History marks such a message with `largeInput` and returns only its preview. |
| PATCH | /api/lari/sessions/{id} | Authenticated user (session owner) | Renames a conversation (`{ "title": "..." }`, trimmed, 1 to 120 characters; `400` otherwise, `404` for another user's or tenant's session). Only the title changes. |
| DELETE | /api/lari/sessions/{id} | Authenticated user | Removes a session in the caller scope and the long messages saved for it. |
| GET | /api/lari/media | Authenticated user | The caller's own media metadata ([User media store](../storage/user-media.md)); never the bytes or the storage key. |
| GET | /api/lari/media/{mediaId}/content | Authenticated user (media owner) | The bytes with `Range` (`206`, `416`), `nosniff`, `no-store` and a sandbox content security policy; `404` for another user's media, `410` once expired or deleted. |
| POST | /api/lari/media/{mediaId}/access | Authenticated user (media owner) | A short access: the provider signed URL, or a host token URL for the route below. |
| GET | /api/lari/media/{mediaId}/shared | Anonymous with a valid access token | The same delivery for an element that cannot send a bearer header; a bad or expired token answers `404`. |
| DELETE | /api/lari/media/{mediaId} | Authenticated user (media owner) | Deletes the bytes at once; `204`, or `404`. |
| POST | /api/fileupload/parse | Authenticated user; lari-fileupload policy | Stores and parses a file up to 25 MiB in the caller's tenant/user partition. |
| POST | /api/lari/runs/{runId}/approvals/{toolCallId}/approve or /reject | Owner or administrator | Approves or rejects a pending tool invocation, records audit and starts run continuation. |
| POST | /api/lari/runs/{runId}/approvals/resume | Owner or administrator | Starts continuation when a run is waiting for approval. |
| POST | /api/lari/runs/{runId}/questions/{toolCallId}/answer or /dismiss | Run owner only | Answers or skips a question of [`ask_user_question`](../runtime/user-questions.md) and resumes the run. |

Runs are started and resumed in a background task by `BackgroundRunDispatch.RunAsync`, shared by the runs controller, the
approvals controller and the SignalR hub. If the orchestrator throws, the helper ends a run that is still `Running` as `Failed`
with one `RunFailed` event; a run that is already terminal or is waiting for approval is left alone. The tenant is read while
the request is alive and passed to the task.

The chat frontend connects to /hubs/lari/runs with SignalR. The host must register durable event history, run/session stores, runtime and event bus and apply the same authentication, tenant claim and CORS policy as HTTP. The hub emits OnEvent messages only (a tool decision is the run event ApprovalDecided, published on the run stream like every other event, so it reaches the subscribers of every replica) and supports replay, tool approval and run resume. The browser client connects with WebSockets only (skipNegotiation), so no session affinity is needed behind several replicas; the ingress must allow WebSocket upgrades.


The module discovery endpoint intersects tenant enablement with modules registered in the current process. It compares names case-insensitively and returns registered modules only; installing a package without registering its descriptor does not expose it as available.

A module marked IsCore cannot be disabled. Enabling a module with RequiredCategory requires an enabled module in that category. When IModuleActivationService is registered, enablement changes run through it so module activation handlers execute; otherwise the controller updates the enablement store directly.

Module parameter reads resolve the effective host setting, tenant setting or declared default. Secret values are masked. Register ISecretEncryptionService before enabling tenant writes to secret parameters; when supplied, the controller encrypts values before persistence. Read-only and host-pinned values cannot be overridden. Missing configuration or binding stores produce 501 on operations that require them.

Storage preference writes require a registered module in the Storage category and an available provider. Enablement is checked by IStorageUsageResolver at runtime, so a disabled provider can be saved as a preference but cannot be used. `AddLariStorage()` supplies an in-memory preference fallback that is not durable; `AddLariMongoStoragePreferenceStore()` and `AddLariPostgresStoragePreferenceStore()` register durable stores (see [Admin and tenant preferences](../storage/admin-and-preferences.md#preference-store)).

Price overrides (any model kind) are host-wide; reads need `lari.billing.manage` and writes also the host-level permission `lari.tenants.manage` (policy `HostPricingManage`): a price is what the provider charges the host, so an override applies to every tenant and no tenant can change another tenant's cost. The routes read no tenant claim for prices (the overview reads it only to list the caller's agents; the audit entry carries the administrator's tenant). The host registers `IEmbeddingPricingOverrideStore` (the name is historical); Runtime provides an in-memory implementation seeded from `EmbeddingPricing:Overrides`, and MongoDB, PostgreSQL and Redis provide durable ones. Runtime changes are lost after restart unless the host supplies durable storage.

`GET /api/lari/budgets/status` uses `IBudgetService` to evaluate the authenticated tenant and user budgets. It accepts no tenant identifier from the request (only the optional `agentId` that selects which agent-scoped budgets also apply) and returns `401` when either identity claim is missing. Product-specific budget administration is outside this framework endpoint.
The Web package provides a bearer handler and, through `AddLariWebApi()`, a module-gate 403 handler and generic ProblemDetails services. It does not register authentication schemes/services, tenant policy, durable stores, CORS or product-specific error formatting. It supplies generic health probes and rate-limit defaults; the host chooses whether to add application policies. The host remains responsible for exposing only routes whose services are configured. See the [API reference](../api/index.md) for the community host surface.

## Optional host extension points

A host or module registers these in dependency injection; without one the behaviour is unchanged. All contracts are in `Lari.AI.Core`.

| Contract | What it adds |
| --- | --- |
| `IApprovalPreviewSource` | Shows the approver what a waiting call would make (subject, version, script, length). It applies the access rules of its records to the reader and returns null when that person may not see them. |
| `ITurnFactsProvider` | Facts the server knows for certain about a person, given to the model at the start of each turn and hidden from the history. |
| `IUserQuestionGuard` | Refuses a question of the agent that would offer the person something that must not be done; the reason goes back to the model. |
| `IRagCollectionKeeperSource` | Names the module record that keeps a retrieval collection; a kept collection is read only for people. |
| `IHomeProfileDirectory` | Says which profile a person has in the home, so the smart home screen can warn about device lists that are not used. |

## Host composition packages

The configuration-driven composition of the reference host is packaged, so another host consumes it instead of copying it. `Lari.AI.Api` is a thin sample host over these packages.

| Package | What a host gets | Pulls |
| --- | --- | --- |
| `Lari.AI.Hosting` | `AddLariApiRunInfrastructure` (`Lari:Runs:*`), `AddLariApiBudgetHolds` (`Lari:Billing:Holds:Mode`), `AddLariApiLargeInputQuota` (`Lari:Chat:QuotaStore`), `UseRedisFirstLoginAttemptStore` (`LoginAttemptStoreSelection`), `AddLariApiAccessCache` (`Lari:Access:Cache:*`), `EnableLariApiConfiguredRagBackendsAsync` (enables the configured Qdrant and Neo4j modules for the bootstrap tenant), `ReplicatedModeOptions` (reads `Lari:Deployment:MultiReplica`), `AddLariApiRateLimitStore` (`Lari:RateLimiting:Store=redis`, so the limit holds across replicas for any host), `ReplicatedModeValidator.Validate` (`Lari:Deployment:MultiReplica`), `LocalDiskLayoutValidator.Validate`, `ApiDataProtection.AddLariApiDataProtection` (takes an application name), `ApiModelCallContentScrubber`, `DefaultModuleSeeding` (`Lari:Modules:SeedDefaults`), and `CoreApiPersistence` with `CoreApiPersistenceSelection.ResolveProvider` (`Lari:Persistence:Provider`). | Core, Runtime, Storage, Extensions.Web, Distribution.Redis, Observability.Logging. No MongoDB, PostgreSQL, Qdrant or Neo4j client. |
| `Lari.AI.Hosting.Status` | `AddLariStatusHealthChecks` (probes of the System status screen: Redis, Qdrant, Neo4j, object storage, Loki, Prometheus, and the Redis storage card), `AddLariMongoReadinessHealthCheck`, `AddLariPostgresReadinessHealthCheck`, `AddLariRedisMemoryHealthCheck`, and `AddLariApiCorePersistenceStores` (selects MongoDB, PostgreSQL or in-memory stores from `ConnectionStrings:*` and `Lari:Persistence:*`, adds the Redis locks and caches, the Redis-first failed-login counter and the access cache). | The Qdrant, Neo4j, MongoDB, Npgsql and StackExchange.Redis clients, and the MongoDB and PostgreSQL persistence adapters. |
| `Lari.AI.Providers.LocalEcho` | `AddLocalEchoChat` and `LocalEchoServiceExtensions.IsSelected` for the offline `local-echo` provider. | Core only. |
| `Lari.AI.Observability.Hosting` | `ApiScrapeEndpointOptions.FromConfiguration` (`Lari:Observability:Metrics:Scrape:*`), `AddLariApiPrometheusScrapeEndpoint` and `MapLariApiScrapeEndpoint` for the anonymous Prometheus scrape endpoint, next to `ConfigureLariObservability`. | The OpenTelemetry Prometheus exporter (pre-release build). |
| `Lari.AI.Persistence.MongoDB` | `RunLariApiMongoMigrationsAsync` creates the collections and indexes of every registered MongoDB store before the host bootstraps its data. | MongoDB driver. |
| `Lari.AI.VectorStorage.Qdrant`, `Lari.AI.Graph.Neo4j` | `AddLariApiQdrantVectorStorage` (`Modules:qdrant:*`) and `AddLariApiNeo4jGraphStorage` (`Modules:neo4j:*`) register the module only when an endpoint is configured and validate the configuration at start. | The adapter's own client. |

A host that wants a different set of stores registers them itself and the clients the probes resolve (`IConnectionMultiplexer`, `QdrantClient`, `IDriver`); `AddLariApiCorePersistenceStores`, `AddLariApiQdrantVectorStorage` and `AddLariApiNeo4jGraphStorage` are the configuration-driven registrations the reference host uses. The assemblies grant no `InternalsVisibleTo` to a host: everything a host needs is public. The Redis storage card reads `INFO` through its own connection built from `ConnectionStrings:Redis` with admin mode on (StackExchange.Redis refuses `INFO` on a connection without it); the shared connection never gets admin mode. Registration order matters: call the store selections after the persistence provider and the runtime registered, as `Lari.AI.Api/Program.cs` does.
