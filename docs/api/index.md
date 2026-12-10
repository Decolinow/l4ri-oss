← [Documentation home](../README.md)

# API Reference

`Lari.AI.Extensions.Web` supplies the reusable ASP.NET Core endpoints and
SignalR integration described here. The adopting application composes these
services into its own host and supplies its authentication policy and storage.
The route table, service registrations and host-ownership notes are in the
[host API guide](../web/host-api.md); this page is the request and response
reference for every controller in that assembly.

**Base URL:** depends on the host. The community Compose profile serves `http://localhost:8080` (see `Lari/Lari.AI.Api/README.md`); the examples below use that address.

**Authentication:** Bearer token in `Authorization` header. Obtain via `/api/auth/login`, `/api/auth/register`, or `/api/auth/external/exchange`.

**Tenant resolution:** The tenant ID is extracted from the authenticated user's claims (`LariClaimTypes.TenantId`). All data operations are scoped to this tenant. Most controllers fall back to the tenant `default` when the claim is missing, `SecretsAdminController` falls back to an empty string, and `GET /api/lari/budgets/status` answers `401`; the [host API guide](../web/host-api.md#authentication-tenant-and-rate-limit-ownership) lists the consequences for a host.

**Error shape:** Validation failures return `400` with `{ "message": "..." }`, and a duplicate name or key on create or update is a `409` with the same body (a few routes return a bare string or `application/problem+json`, noted where it applies). Routes that need a store or service the host did not register answer `404` or `501` as documented per route. A module that is not enabled for the tenant yields `403` through `ModuleNotEnabledExceptionHandler`.

**Rate limiting:** A small set of endpoints enforce request-rate ceilings (independent of budget/spend limits) to protect shared infrastructure. See [Rate Limiting](#rate-limiting) below.

**JSON:** `AddLariApiControllers()` adds `JsonStringEnumConverter` (enums are strings) and `AgentRunIdJsonConverter` (run ids are plain GUID strings) to the controller and SignalR serializers (`ConfigureLariJsonConverters` in `Lari/Lari.AI.Extensions.Web/DependencyInjection/LariEndpointExtensions.cs`). Other serializer options are the ASP.NET Core defaults, so output property names are camelCase and input names match case-insensitively.

## Endpoint Overview

| Group | Route Prefix | Auth | Description |
| --- | --- | --- | --- |
| Platform Status | `/api/lari/status` | Anonymous | Runtime status endpoint |
| Health | `/health`, `/health/ready`, `/health/live` | Anonymous | Liveness, readiness and aggregate probes |
| Metrics scrape (reference API only) | `/metrics` (configurable) | Anonymous, opt-in | Prometheus scrape endpoint of `Lari.AI.Api`; see [Metrics scrape endpoint](#metrics-scrape-endpoint) |
| Authentication | `/api/auth` | Mixed | Bootstrap, login, register, profile, tenant switch |
| Multi-Factor Authentication | `/api/auth/mfa` | Mixed | TOTP challenge verification, enrollment, disable |
| External Auth | `/api/auth/external` | Anonymous | OAuth provider flow (Google, GitHub) |
| Modules (caller) | `/api/modules` | Authenticated | Names of the modules enabled for the caller's tenant |
| Agents | `/api/lari/agents` | `lari.runs.execute` | List enabled agents visible to the caller |
| Runs | `/api/lari/runs` | Mixed | List the caller's own run history with filters and keyset paging; start runs with `lari.runs.execute`; cancel and read events as owner or with `lari.runs.manage_all` |
| Admin — Run history | `/api/admin/runs`, `/api/admin/runs/filters` | `lari.runs.read_all` | The run history of every user of the tenant and the choices that fill its filter controls |
| Admin — Memory graph | `/api/admin/memory/graph` | `lari.knowledge.manage`; another user's data needs `lari.memories.read_all` | The memory map and the entities and relations graph of a user, extraction jobs, retry and a dry-run extraction preview |
| Sessions | `/api/lari/sessions` | Authenticated | Session CRUD, rename, history and event history |
| Approvals | `/api/lari/runs/{runId}/approvals` | Authenticated | Approve/reject tool calls, resume |
| CLI Agent Approvals | `/api/lari/cli-approvals` | Authenticated | List, approve, reject and revoke CLI agent operations |
| Background actions | `/api/lari/approvals/background` | Authenticated | List, read, approve, deny and cancel the durable actions of background tools (see [Background tools](../runtime/background-tools.md)) |
| Approvals inbox | `/api/lari/approvals` | Authenticated | Read-only list of the tool calls that wait for a decision and of the decisions taken (decisions use the run approval endpoints above) |
| User Memories | `/api/lari/memories` | Authenticated | List and erase the long-term memories of a user; administrators browse, filter and delete memories of the whole tenant |
| Admin — Graph | `/api/admin/graph` | `lari.knowledge.manage` | Read-only explorer of the RAG document graph (the Entities mode of the RAG Graph tab): counts, entity search, entity detail with neighbors and sources |
| Budgets | `/api/lari/budgets` | Authenticated | Budget status |
| File Upload | `/api/fileupload` | Authenticated | Document parsing and agent-file staging |
| Admin — Settings/Users/Agents/Budgets | `/api/admin` | Per route: `lari.system.configure` (settings), `lari.profiles.manage` (users), `lari.agents.manage` (agents, tools), `lari.billing.manage` (budgets), `lari.knowledge.manage` (memory policy) | System, context and presentation settings, users, agents, tools, budgets |
| Admin — Memory | `/api/admin/memory-policy`, `/api/admin/memory/ranking-policy`, `/api/admin/memory/policies`, `/api/admin/memory/embedding` | `lari.knowledge.manage` | Governance policy, ranking policy, search templates, memory activity audit and the embedding of the vector tier |
| Admin — Usage Analytics | `/api/admin/analytics/usage` | `lari.usage.read` (the rollups: `lari.billing.manage`) | Aggregated token usage and cost |
| Admin — Usage Export | `/api/admin/analytics/usage/export` | `lari.billing.manage` | Status and manual run of the Parquet export of the usage data |
| Admin — Security Audit | `/api/admin/security-audit` | `lari.audit.read` | Auditable security event trail |
| Admin — RAG | `/api/admin/rag` | `lari.knowledge.manage` | Collections, documents, previews, import settings and search policies |
| Admin — Integrations | `/api/admin/integrations` | `lari.integrations.manage` | API tools and MCP servers |
| Admin — Placeholders | `/api/admin/placeholders` | `lari.agents.manage` | Placeholder management |
| Admin — Prompts | `/api/admin/prompts` | `lari.agents.manage` | Reusable prompt catalog and composition |
| Admin — Skills | `/api/admin/skills` | `lari.agents.manage` | Tenant skill catalog and `SKILL.md` import/export |
| Admin — Secrets | `/api/admin/secrets` | `lari.secrets.manage` | Encrypted secret key management |
| Admin — Modules | `/api/admin/modules` | `lari.system.configure` | Module enablement, parameters, vector store and backend bindings |
| Admin — System status | `/api/admin/system/status`, `/api/admin/system/status/support-report`, `/api/admin/system/storage`, `/api/admin/system/storage/refresh` | `lari.status.view`; the `host` section (and the install-wide `host` part of the storage answer) also needs `lari.platform.view` (and nothing else opens it) | State of the install: providers, stores, budgets, pending approvals, needs-attention list; host persistence, dependency health, retention, limits, backup, telemetry, build; the same as a Markdown support report; the data each store holds (the Storage and health view) |
| Admin — Storage | `/api/admin/storage/preferences` | `lari.system.configure` | Per-usage storage provider overrides |
| Admin — Pricing | `/api/admin/pricing/overview`, `/api/admin/pricing/overrides` | `lari.billing.manage` | The price in force per model and host-wide price overrides of any kind (the Pricing screen) |
| Admin — Embedding pricing | `/api/admin/embedding-pricing/overrides` | `lari.billing.manage` | Host-global embedding price overrides (older route, same store) |
| Admin — Pricing catalog | `/api/admin/pricing/catalog` | `lari.billing.manage` | Read-only bundled public price catalog and how old it is |
| Admin — Effective prices | `/api/admin/pricing/effective` | `lari.billing.manage` | Read-only effective price of each catalog chat and embedding model and its source |
| Admin — Tenants | `/api/admin/tenants` | `TenantCatalogManage` policy | Tenant catalog, mode and cross-tenant access |
| Admin — Access profiles and permission catalogue | `/api/admin/access-profiles`, `/api/admin/permissions` | `lari.profiles.manage` | Custom access profiles (CRUD, clone, usage) and the catalogue of permissions a profile can hold; see [Access profiles](#admin--access-profiles-apiadminaccess-profiles) |
| SignalR Hub | `/hubs/lari/runs` | Authenticated | Real-time run events |

Controllers and routes live in `Lari/Lari.AI.Extensions.Web/Controllers/`. The sections below give request and response shapes for every route; the access rules per route are also tabulated in the [host API guide](../web/host-api.md#endpoint-contract). Routes are matched case-insensitively, so `/api/lari/Runs` and `/api/lari/runs` are the same route.

---

## Rate Limiting

Independent of budget enforcement, a small number of endpoints are protected by
per-caller request-rate ceilings (`Microsoft.AspNetCore.RateLimiting`). Exceeding a limit
returns `429 Too Many Requests` with a `Retry-After` header (seconds; 60 when the limiter gives no hint).
`AddLariCoreRateLimiting()` registers the policies below
(`Lari/Lari.AI.Extensions.Web/DependencyInjection/LariRateLimitingExtensions.cs`); the policy names are constants in `LariRateLimitPolicyNames`.
A host that calls `AddLariWebApi()` but not `AddLariCoreRateLimiting()` must register policies with these names itself, because the controllers reference them. `AddLariCoreRateLimiting(configuration)` reads the limits of the first two policies from `Lari:RateLimiting:Runs:PermitPerMinute` and `Lari:RateLimiting:Auth:PermitPerMinute` (defaults 30 and 10, a value outside 1 to 1000000 stops the host at start); `Lari:RateLimiting:Enabled=false` keeps the policies registered but admits every request, for every policy of the table. The partition keys do not change. The windows live in each process by default (`Lari:RateLimiting:Store=process`: with several replicas every replica admits the full limit); a host that registers an `ILariRateLimiterFactory` (`Lari.AI.Extensions.Web.RateLimiting`) decides where the window of every partition lives, and the reference host registers the Redis one with `Lari:RateLimiting:Store=redis`, so the limit holds across replicas (see [Several replicas](../persistence/index.md#several-replicas)).

| Policy | Endpoints | Partition key | Limit |
| --- | --- | --- | --- |
| `lari-auth` | `POST /api/auth/login`, `POST /api/auth/mfa/verify` | Caller IP address (no identity exists yet) | 10 requests / minute (`Lari:RateLimiting:Auth:PermitPerMinute`), fixed window |
| `lari-runs` | `POST /api/lari/runs` | `tenantId:userId` | 30 requests / minute (`Lari:RateLimiting:Runs:PermitPerMinute`), sliding window (4 segments) |
| `lari-fileupload` | `POST /api/fileupload/parse`, `POST /api/admin/rag/collections/{collectionId}/documents/preview` | `tenantId:userId` | 10 requests / minute, sliding window (4 segments) |
| `lari-rag-description` | `POST /api/admin/rag/previews/{previewId}/description` | `tenantId:userId` | 5 requests / minute, sliding window (4 segments) |

Repeated failed MFA guesses against one specific challenge code are bounded separately by a
lockout in the authentication service (see [Security — MFA](../security/index.md)); the `lari-auth`
policy above bounds overall request volume, not per-challenge guesses.

---

## Platform Status (`/api/lari/status`)

### `GET /api/lari/status`

Returns runtime status: the version, counts of enabled agents, tools and providers, whether RAG is available and the registered modules. Mapped by `MapLariStatus()` with `AllowAnonymous()` (`Lari/Lari.AI.Extensions.Web/DependencyInjection/LariEndpointExtensions.cs`); the response is a `LariSystemStatus` built by `DefaultLariStatusService`. The counts are host-wide (tenant id `""`), so a host that does not want them public should map the route itself.

**Auth:** Anonymous

**Response `200 OK`:**
```json
{
  "version": "0.1.0-beta-02",
  "serverTime": "2026-11-23T10:00:00Z",
  "agentCount": 3,
  "toolCount": 14,
  "providerCount": 1,
  "isRagEnabled": true,
  "enabledFeatures": ["StandardRuntime", "RAG"],
  "componentStatus": { "AgentRegistry": "OK", "ToolRegistry": "OK", "ProviderStore": "OK" },
  "modules": [ { "name": "openrouter", "category": "ModelProvider", "displayName": "OpenRouter" } ]
}
```

Module entries are abridged here. `componentStatus` values are fixed `OK` strings (they do not probe the registries); use the health probes below for liveness and readiness.

## Health probes

`MapLariHealthChecks()` maps three anonymous probes. `GET /health` runs every health check the host registered, `GET /health/ready` runs the checks tagged `ready` (the built-in `self` check is tagged `ready`), and `GET /health/live` runs none and only proves the process answers. The package registers no dependency checks (database, cache, provider); the host adds and tags them. Responses are the ASP.NET Core health-check text (`Healthy`, `Degraded`, `Unhealthy`); `Unhealthy` answers `503`.

## Metrics scrape endpoint

The reference API host (`Lari.AI.Api`, not the `Lari.AI.Extensions.Web` controller assembly) can map a Prometheus scrape endpoint. It is opt-in twice: `Lari:Observability:Enabled=true` and `Lari:Observability:Metrics:Scrape:Enabled=true`. `Lari:Observability:Metrics:Scrape:Path` defaults to `/metrics` and `Lari:Observability:Metrics:Scrape:Port` optionally restricts the endpoint to one local port (a request on another port gets `404`). The endpoint is anonymous because scrapers carry no user token: keep it off the public ingress. Keys, the exporter dependency and the startup diagnostic are in [Observability](../observability/index.md#scrape-endpoint-of-the-reference-api).

---

## Authentication (`/api/auth`)

### `GET /api/auth/status`

Check if bootstrap is required and which auth methods are available.

**Auth:** Anonymous

**Query parameters:**
| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `tenantId` | string | `"default"` | Tenant to check |

**Response `200 OK`:**
```json
{
  "requiresBootstrap": true,
  "registrationEnabled": false,
  "passwordRegistrationEnabled": false,
  "googleAuthenticationEnabled": false,
  "gitHubAuthenticationEnabled": false,
  "googleConfigured": false,
  "gitHubConfigured": false,
  "tenantMode": "SingleTenant",
  "tenantId": "default",
  "locale": null,
  "currency": null,
  "timeZone": null
}
```

### `POST /api/auth/bootstrap`

Create the first administrator for the first tenant. Only available while that tenant has no users. By default, bootstrap accepts any tenant ID; `Authentication:TenantBootstrapAllowlist` can restrict first-admin creation. `Authentication:BootstrapRestrictedPermissions` (comma-separated permission ids, empty by default) makes the host also create a custom profile `Bootstrap restricted permissions` with those ids and assign it to the first administrator; this is how the first holder of a grant-restricted permission appears. An id that is not a valid permission id, starts with `lari.` or is host-level is `400` before anything is written. The response is a `UserAccessProfile`, not a login session, so authenticate separately after bootstrap. The allowlist, first-tenant conflict and credential checks run before any write, so a rejected request leaves no tenant or global setting behind.

**Auth:** Anonymous

**Request body:**
```json
{
  "tenantId": "default",
  "userName": "admin",
  "email": "admin@example.com",
  "displayName": "Administrator",
  "password": "secure-password"
}
```

**Response `201 Created`:** `UserAccessProfile`

**Errors:**
- `403` — Tenant ID is outside the configured bootstrap allowlist, or the first tenant is inactive
- `409` — Administrator already registered, or the requested ID conflicts with the configured first tenant
- `400` — Validation error

### `POST /api/auth/register`

Self-register a new local user account.

**Auth:** Anonymous

**Request body:**
```json
{
  "tenantId": "default",
  "userName": "user1",
  "email": "user1@example.com",
  "displayName": "User One",
  "password": "password"
}
```

**Response `200 OK`:** `AuthenticationResult` (access token + profile)

**Errors:**
- `403` — Self-registration disabled
- `409` — Bootstrap not completed

### `POST /api/auth/login`

Authenticate with email/username and password.

**Auth:** Anonymous

**Request body:**
```json
{
  "tenantId": "default",
  "email": "user@example.com",
  "password": "password"
}
```

The `Credential` field accepts `identifier`, `userName`, or `email` (checked in that order).

**Response `200 OK`:**
```json
{
  "accessToken": "...",
  "expiresAt": "2026-08-01T00:00:00Z",
  "profile": { ... }
}
```

**Errors:**
- `401` — Invalid credentials (subject to lockout after 5 failures)

**Rate limit:** `lari-auth` policy (see [Rate Limiting](#rate-limiting)).

If the account has MFA enabled, the response instead is:
```json
{ "mfaRequired": true, "mfaChallengeCode": "..." }
```
Exchange `mfaChallengeCode` via `POST /api/auth/mfa/verify` to obtain the session.

---

## Multi-Factor Authentication (`/api/auth/mfa`)

TOTP-based (RFC 6238) second factor. See [Security — Multi-Factor Authentication](../security/index.md)
for the enrollment/verification flow and recovery codes.

### `POST /api/auth/mfa/verify`

Complete login by exchanging a pending MFA challenge for an access token.

**Auth:** Anonymous (the challenge code itself is the credential)

**Rate limit:** `lari-auth` policy — bounds overall request volume. Repeated wrong codes
against the *same* challenge are separately locked out after 5 failures by the
authentication service, independent of this HTTP-level policy.

**Request body:**
```json
{ "mfaChallengeCode": "...", "code": "123456" }
```

**Response `200 OK`:** session (same shape as `POST /api/auth/login`).

**Errors:**
- `401` — Invalid code or expired/locked-out challenge

### `POST /api/auth/mfa/enroll`

Begin MFA enrollment for the current user: generates and stores a pending TOTP secret.

**Auth:** Authenticated

**Response `200 OK`:** enrollment payload (TOTP secret, otpauth URI for QR code generation).

### `POST /api/auth/mfa/enroll/confirm`

Confirm enrollment by verifying one TOTP code generated from the pending secret. On success,
MFA becomes active for the account and one-time recovery codes are issued.

**Auth:** Authenticated

**Request body:**
```json
{ "code": "123456" }
```

**Response `200 OK`:** confirmation payload including recovery codes (shown once).

**Errors:**
- `400` — Invalid code, or no enrollment pending

### `POST /api/auth/mfa/disable`

Disable MFA for the current user after verifying one current TOTP code.

**Auth:** Authenticated

**Request body:**
```json
{ "code": "123456" }
```

**Response:** `204 No Content`

**Errors:**
- `400` — Invalid code

---

### `GET /api/auth/me`

Get the current user's access profile.

**Auth:** Authenticated

**Response `200 OK`:** `UserAccessProfile`. `profileIds` and `profiles` (`[{ "id", "name", "builtIn" }]`) are what the user holds; `roles` (the names of the built-in profiles held) and `permissions` (the union of the profiles plus the two host-level grants) are the effective values, read on every request.

### `PATCH /api/auth/me`

Change the display name of the current user. It is the only profile field a user can edit; e-mail, user name and access profiles stay with an administrator. The audit trail records a `ProfileUpdated` entry.

**Auth:** Authenticated

**Request body:**
```json
{ "displayName": "Ana Souza" }
```

**Response `200 OK`:** `UserAccessProfile`

**Errors:**
- `400` — The name is empty, longer than 80 characters or contains control characters
- `401` — No signed-in user, or the account is inactive
- `501` — The host's authentication service does not support changing the name

### `POST /api/auth/me/password`

Change the password of the current user. The current password is verified first and counts toward the same lockout as sign-in (5 wrong attempts, 15 minutes), under its own counter. On success every session of the user in the tenant ends, the caller's included, and a fresh session is returned; the client stores it and stays signed in. Neither password appears in a response, a log or the audit trail (`PasswordChanged` and `PasswordChangeFailed` entries carry no secret). The route uses the `lari-auth` rate-limit policy.

**Auth:** Authenticated

**Request body:**
```json
{ "currentPassword": "…", "newPassword": "…" }
```

**Response `200 OK`:** `AuthenticationResult` (the new session)

**Errors:**
- `400` — `code: "password_policy"`: the new password is shorter than 8 characters or equal to the current one
- `403` — `code: "invalid_current_password"`: the current password is wrong, or the change is locked after too many wrong attempts
- `409` — `code: "no_local_password"`: the account signs in through an external provider
- `429` — Rate limit reached
- `501` — The host's authentication service does not support changing the password

### `GET /api/auth/me/preferences`

Read the display preferences of the current user in the current tenant, so they follow the user across browsers. A user in two tenants has two documents. A user who never saved one gets an empty document (never `404`).

**Auth:** Authenticated

**Response `200 OK`:**
```json
{ "preferences": { "theme": "dark", "density": "compact", "locale": "pt-BR" }, "updatedAt": "2026-11-27T12:00:00+00:00" }
```
`preferences` is `{}` and `updatedAt` is `null` when nothing was saved.

**Errors:**
- `401` — No signed-in user
- `501` — The host has no preferences store; the console keeps the settings in the browser

### `PUT /api/auth/me/preferences`

Replace the whole document (last write wins). Only these keys and values are accepted; anything else is refused, so the document can never hold a secret.

| Key | Values |
| --- | --- |
| `theme` | `system`, `light`, `dark` |
| `density` | `compact`, `default`, `comfortable` |
| `chatDisplayMode` | `default`, `debug` |
| `messageTextSize` | `small`, `default`, `large` |
| `motion` | `system`, `on`, `off` |
| `sendMode` | `enter`, `modifier` |
| `locale` | `tenant`, `en-US`, `en-GB`, `pt-BR`, `pt-PT`, `es-ES`, `fr-FR`, `de-DE`, `it-IT`, `ja-JP` |
| `timeZone` | `tenant`, `browser` |

**Auth:** Authenticated

**Request body** (at most 4 KB):
```json
{ "preferences": { "theme": "dark", "density": "compact" } }
```

**Response `200 OK`:** the stored document, in the same shape as the `GET` response, with the new `updatedAt`.

**Errors:**
- `400` — A key outside the whitelist, a value outside its list, a `null` value or no `preferences` object; nothing is stored
- `401` — No signed-in user
- `413` — The body is larger than 4 KB
- `501` — The host has no preferences store

### `GET /api/auth/roles`

Get the current user's effective roles: the names of the built-in access profiles the user holds (custom profiles never appear here; see `profileIds` of `GET /api/auth/me`).

**Auth:** Authenticated

**Response `200 OK`:** `string[]`

### `GET /api/auth/tenants`

List the active tenants the caller has a membership in, with the caller's access in each (`profileIds`, `profiles`, and the effective `roles` and `permissions`). Tenants that are not `Active` are omitted. `401` when the token carries no user id.

**Auth:** Authenticated

**Response `200 OK`:**
```json
[
  {
    "tenantId": "default",
    "displayName": "Default",
    "isFirst": true,
    "profileIds": ["administrator"],
    "profiles": [{ "id": "administrator", "name": "Administrator", "builtIn": true }],
    "roles": ["Administrator"],
    "permissions": ["lari.agents.manage", "lari.runs.execute", "..."]
  }
]
```

### `POST /api/auth/switch-tenant`

Issue a session for another tenant the caller belongs to. The session of the tenant being left is revoked (a switch to the tenant the caller is already in leaves nothing, so it only issues a new session and the current token stays valid), and the switch is written to the security audit trail (`TenantSwitched`).

**Auth:** Authenticated, with an active membership in the target tenant

**Request body:** `{ "tenantId": "other" }`

**Response `200 OK`:** `AuthenticationResult` for the target tenant. `403` without an active membership, `401` when no session can be issued, and the tenant-validation errors of login (unknown or inactive tenant) otherwise.

### `GET /api/auth/profiles`

List all user profiles for the tenant, with `profileIds`, `profiles` and the effective `roles` and `permissions`.

**Auth:** `lari.profiles.manage`

**Response `200 OK`:** `UserAccessProfile[]`

### `POST /api/auth/profiles`

Admin-create a user and give them access profiles. The caller must hold `lari.profiles.manage` and may assign only profiles that grant nothing the caller lacks (see [Access profiles](#admin--access-profiles-apiadminaccess-profiles)). `roles` or `permissions` in the body are a `400` (the request type is closed).

**Auth:** `lari.profiles.manage`

**Request body:**
```json
{
  "userName": "developer1",
  "email": "dev@example.com",
  "displayName": "Developer One",
  "password": "password",
  "profileIds": ["developer"]
}
```

**Response `200 OK`:** `UserAccessProfile`

### `POST /api/auth/logout`

Revoke the current session token.

**Auth:** Authenticated

**Response `204 No Content`**

---

## External Authentication (`/api/auth/external`)

### `GET /api/auth/external/{provider}`

Initiate an OAuth flow with the specified provider (`google` or `github`).

**Auth:** Anonymous

**Query parameters:**
| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `tenantId` | string | `"default"` | Tenant for the session |

**Response:** HTTP 302 redirect to the provider's authorization URL.

### `GET /api/auth/external/complete/{provider}`

OAuth callback endpoint. Validates the external identity, creates or links the account, and redirects to the frontend with a one-time code.

**Auth:** External cookie (set by the OAuth middleware)

**Response:** HTTP 302 redirect to `{Frontend__BaseUrl}?oauthCode=...&provider=...`

### `POST /api/auth/external/exchange`

Exchange a one-time OAuth code for a session token.

**Auth:** Anonymous

**Request body:**
```json
{
  "code": "opaque-code-from-redirect"
}
```

**Response `200 OK`:** `AuthenticationResult`

**Errors:**
- `401` — Code expired or already used

---

## Agents (`/api/lari/agents`)

### `GET /api/lari/agents`

List the enabled agents the caller may run in the current tenant, ordered by name. An agent is listed only when it is enabled, belongs to the tenant (or is shared) and passes `AgentAccessPolicy.CanRun` for the caller. `isDefault` marks the tenant default agent (`defaultAgentId` of the system settings) or, when none is set or it is not visible, the built-in orchestrator (`AgentKind.BuiltInDefaultOrchestrator`, or an agent named `DefaultAgent`).

**Auth:** `lari.runs.execute` (`403` with code `permission_required` otherwise)

**Response `200 OK`:**
```json
[
  {
    "id": "019fa...",
    "name": "assistant",
    "description": "A helpful assistant",
    "versionId": "019fa...",
    "isDefault": false,
    "resolvedProvider": null
  }
]
```

`resolvedProvider` is `null` except on the default agent. There it says which provider and model the chat will use for this tenant: `{ "source": "automatic", "provider": "openrouter", "displayName": "OpenRouter", "model": "google/gemini-3.5-flash-lite" }` when the agent pins no provider and the first usable provider of `DefaultAgent:ProviderPreference` was resolved, `{ "source": "pinned", ... }` when the agent names its provider, or `{ "source": "none", "provider": null, "displayName": null, "model": null }` when no provider is enabled and configured (a run then fails with `provider_not_configured`). The chat's agent selector reads it (`Automatic — DefaultAgent (OpenRouter · model)`).

---

## Runs (`/api/lari/runs`)

### `POST /api/lari/runs`

Create and start a new agent run.

**Auth:** `lari.runs.execute`

**Request body:**
```json
{
  "agentId": "019fa...",
  "agentName": "assistant",
  "input": "How much is 123 + 456?",
  "sessionId": "019fb...",
  "useDefaultAgent": false,
  "fileContents": [
    {
      "fileName": "data.csv",
      "fileId": "019f...",
      "sizeBytes": 123456,
      "lineCount": 842
    }
  ]
}
```

- Exactly one way of choosing the agent is needed: `agentId`, `agentName` or `useDefaultAgent: true`. If both `agentId` and `agentName` are provided, `agentId` takes precedence. `useDefaultAgent` cannot be combined with an explicit agent (`400`); it resolves the tenant's `defaultAgentId` setting and falls back to the built-in orchestrator.
- The agent must be enabled, in the caller's tenant and runnable by the caller; otherwise the request is a `400` (`A valid agentId or agentName is required.`).
- `input` has no small cap: up to `Lari:Chat:InlineInputCharacters` (12,000) characters reach the model as typed, a longer message is saved as a file and the model receives a preview, the size and the path (see [Long input as a file](../runtime/long-chat-input.md)), and a message over `Lari:Chat:MaxInputCharacters` (5,000,000) is refused with `413`. It may be empty only when `fileContents` is not.
- `sessionId` is optional. If omitted, a new session is created. A session owned by another user is refused.
- `fileContents` is optional. Use `fileId` for files returned by
  `POST /api/fileupload/parse`; the run injects a bounded manifest and the
  agent reads the file with authorized tools. Inline `content` remains
  supported for legacy clients; an inline `content` over `InlineInputCharacters` is saved as a file the same way and its text replaced by a preview and the path (not for [CLI agents](../runtime/cli-agents.md#attachments-citations-and-delegation), which need uploaded files and a profile that enables attachments).

**Response `200 OK`:**
```json
{
  "runId": "019fc...",
  "sessionId": "019fb...",
  "inlineInputCharacters": 12000,
  "largeInput": null
}
```

`inlineInputCharacters` is the host's `Lari:Chat:InlineInputCharacters`. `largeInput` is `null` for a message that went to the agent as typed, and otherwise says what the host did with it: `{ "delivery": "File" | "CliAttachment" | "PreviewOnly", "fileId", "fileName", "characters", "lines", "approxTokens", "previewCharacters" }`. For a native agent `delivery` is `File` here (whether the agent has `read_file` is only known when the run starts; the history reports `PreviewOnly` afterwards); for an external CLI agent it is already `CliAttachment` or `PreviewOnly`.

The run executes in the background. Subscribe via SignalR to receive events.

### `GET /api/lari/chat/limits`

**Auth:** any signed-in user (the same values for everyone; nothing about the caller). The limits of one chat message, so the composer can show them before the first send (the create-run answer reports only the inline limit, and only after a message was sent). **Response `200 OK`:** `{ "inlineInputCharacters": 12000, "maxInputCharacters": 5000000, "previewCharacters": 1500 }`, the host's `Lari:Chat:InlineInputCharacters` (a longer message is saved as a file and the agent gets a preview), `MaxInputCharacters` (a message or an inline attached text longer than this is refused with `413` and the code `input_too_large`) and `PreviewCharacters` (how much of a saved message the model still sees). `401` without a token. The chat screen reads it once when it mounts.

**Errors:**
- `400` — Invalid or missing agent, empty input without attachments, an unknown or foreign `fileId`, or attachments refused by the CLI attachment policy
- `413` — The message (or an inline attachment text) is over `Lari:Chat:MaxInputCharacters`, or the request body is over `MaxInputCharacters * 6 + 4 MiB`. The body is always `{ "code": "input_too_large", "message": "...", "maxCharacters": 5000000 }`; the message states the size and the limit. A proxy in front of the host answers with its own page when its limit is lower
- `413` (second form) — A saved-message storage cap would be exceeded: `{ "code": "large_input_quota_exceeded", "message": "...", "cap": "Lari:Chat:MaxLargeInputBytesPerSession", "limit": 209715200, "used": 200000000 }`. `cap` names the key that was reached (`MaxLargeInputFilesPerSession`, `MaxLargeInputBytesPerSession` or `MaxLargeInputBytesPerUser`); nothing was written for the request. Delete conversations to free room (see [Storage caps](../runtime/long-chat-input.md#storage-caps))
- `503` — The long message could not be saved: `{ "code": "large_input_unavailable", "message": "..." }`. Nothing is left behind and the request can be repeated
- `403` — Missing permission, or a session owned by another user
- `404` — Session not found

A request that is refused after part of it was processed (an unknown attachment, a storage failure) leaves no saved file and no new session behind.

**Rate limit:** `lari-runs` policy (see [Rate Limiting](#rate-limiting)).

### `GET /api/lari/runs`

List the authenticated caller's own runs in the active tenant, newest first, with optional filters and keyset paging. This is the data source for the shared frontend's run history page. It does not
require `lari.runs.execute`; the API requires a user identity and scopes results to that user (another user's runs are never listed here: an administrator with `lari.runs.read_all` uses [`GET /api/admin/runs`](#admin--run-history-apiadminruns)).
Delegated child runs are **included by default**, each with its parent (`parentRunId`, `isDelegated`); `includeChildren=false` lists top-level runs only.

**Auth:** Authenticated

**Query parameters** (every filter is optional and the set filters are combined with AND):

| Parameter | Type | Default | Meaning |
| --- | --- | --- | --- |
| `limit` | int | 50 | 1–100 |
| `cursor` | string | none | The `nextCursor` of the previous page (see below) |
| `sort` | string | `created_desc` | `created_desc` (newest), `created_asc` (oldest) or `duration_desc` (longest first; runs that have not ended come last) |
| `agentId` | guid | none | Runs of one agent, by id |
| `agentName` | string | none | Runs whose stored agent name is exactly this one (for a deleted agent and for the name box) |
| `state` | string, repeatable or comma separated | none | `Created`, `Queued`, `Running`, `WaitingForApproval`, `Completed`, `Failed`, `Cancelled`, `TimedOut` |
| `from`, `to` | date-time | none | Created at or after `from` and before `to` (UTC, half-open) |
| `q` | string | none | Case-insensitive "contains" over the **first 200 characters of the user message** (2 to 100 characters, matched literally: `%`, `_` and `*` are ordinary characters). It does not search outputs, events or the rest of a long message |
| `sessionId` | string | none | Runs of one chat session |
| `provider`, `model` | string | none | The model provider and model the run resolved to (exact) |
| `includeChildren` | bool | `true` | `false` hides delegated child runs |
| `count` | string | `none` | `exact` counts the matches up to 10,000 (`capped: true` beyond); `estimate` counts up to 100,000 and is flagged `approximate`; `none` returns no count (a count is a scan). `exact` needs at least one filter: on this own route the caller is already the filter, so a bare `count=exact` counts the caller's own runs; on `GET /api/admin/runs` a bare `count=exact` answers `400 count_requires_filter` |

`userId` is not accepted on this route (`400` `user_filter_not_allowed`).

**Response `200 OK`:**

```json
{
  "items": [
    {
      "runId": "019fc...",
      "sessionId": "019fb...",
      "agent": { "id": "3f2a9c1d-...", "name": "Billing agent", "deleted": false, "shortId": "3f2a9c1d" },
      "agentName": "Billing agent",
      "owner": { "id": "u-1", "name": "Ana Souza", "deleted": false },
      "summary": "Where is my order 4711?",
      "state": "Completed",
      "createdAt": "2026-11-22T12:00:00Z",
      "startedAt": null,
      "completedAt": "2026-11-22T12:00:12Z",
      "durationMs": 12000,
      "executionMode": "Model",
      "provider": "openrouter",
      "model": "openai/gpt-4o-mini",
      "parentRunId": null,
      "rootRunId": null,
      "isDelegated": false,
      "childCount": 2,
      "cost": { "amount": 0.00123, "currency": "USD", "estimated": false },
      "hasApproval": false
    }
  ],
  "limit": 50,
  "hasMore": true,
  "nextCursor": "v1.CfDJ8...",
  "count": { "value": 120, "capped": false, "approximate": false }
}
```

- **Agent label.** `agent.name` follows the one rule the usage analytics use (`AgentLabelResolver`): the agent's current name while it exists (a rename shows at once), else the name stored on the run when it was created, with `deleted: true`, else `null` with `deleted: true` (a client shows "unknown agent" and `shortId`, the first eight characters of the id; the raw id is never the label). `agentName` is the same label as one string ("Unknown agent" when there is none). Runs created before the name was stored have no name: they show as an unknown agent once their agent is deleted (there is no backfill).
- **`summary`** is the start of the user message cut to 80 characters (a long message saved as a file shows its preview).
- **`executionMode`** is the run's own mode (`Auto`, `Model` or `Deterministic`), not the agent's execution kind (`lari`, `claude-code`, ...). `provider` and `model` are what the run resolved to.
- **`durationMs`** runs from the start (the creation time when no start was recorded) to the end; `null` while the run has not ended. `startedAt`, `completedAt`, `sessionId`, `parentRunId`, `rootRunId` and `cost` can be null.
- **`childCount`** is the number of direct delegated child runs. **`cost`** is the sum of the priced rows the usage ledger holds for that run id (a delegated child has its own); `null` when it holds none. **`hasApproval`** is true while the run waits for a tool-call approval and stays true once it went through one.
- The page is enriched with one grouped query per kind (children, ledger cost, agents, owners), never one per row.
- **Keyset paging.** `nextCursor` is `null` on the last page; pass it back as `cursor` with the same filters and `sort`. It is opaque and tamper-proof (authenticated with the host's data protection keys, bound to the tenant and the sort): a run that arrives between two pages is neither repeated nor skipped. A cursor that does not verify (edited, from another tenant or sort, or made before the keys changed) answers `400` with `code: "invalid_cursor"`; reload the list. There is no `offset`.

Errors answer `400 Bad Request` with `{ "code": ..., "message": ... }`: `invalid_limit`, `invalid_state`, `invalid_text`, `invalid_sort`, `invalid_count`, `count_requires_filter`, `invalid_period`, `invalid_cursor`, `user_filter_not_allowed`.

### `POST /api/lari/runs/{runId}/cancel`

Request cooperative cancellation of an active run. The owning orchestrator (which may be a
different API instance — cancellation requests are stored durably, not held in-process)
observes the request and stops the run, emitting `RunCancelled` through the normal event
stream (also when the request arrives while the model is still streaming: the run ends `Cancelled`, never `RunFailed`). For an active run this endpoint does not itself change run state. A run that is
`WaitingForApproval` has no executing owner to observe the request, so the runtime ends it directly.

**Auth:** Authenticated. Only the run's owner or a holder of `lari.runs.manage_all` may cancel it.

**Response `202 Accepted`** (run executing):
```json
{ "message": "Cancellation requested." }
```

**Response `200 OK`** (run waiting for approval, cancelled at once): `{ "message": "Run cancelled." }`

**Errors:**
- `404` — Run not found, or not accessible to the caller
- `409` — Run is already in a terminal state (`Completed`, `Failed`, `Cancelled`, `TimedOut`), or an approval resume claimed the waiting run first

### `GET /api/lari/runs/{runId}/events`

Replay the durable event history of a run from `IAgentRunEventStore`. Unlike a SignalR subscription it works after the live bus has dropped its history and needs no connection. `runId` may be a root run or a nested delegated run; both resolve to the root run's full history.

**Auth:** Authenticated. Only the run's owner or a holder of `lari.runs.manage_all`.

**Query parameters:**

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `afterSequence` | long | 0 | Return only events with a higher `sequence`; negative values return `400` |

**Response `200 OK`:** `AgentRunEvent[]` in sequence order (`type`, `message`, `timestamp`, `eventId`, `schemaVersion`, `runId`, `rootRunId`, `parentRunId`, `sourceRunId`, `agentName`, `tenantId`, `sessionId`, `sequence`, `data`). `404` when the run does not exist or is not accessible.

The first-level keys of `data` are camelCase on every route that carries events (this one, `GET /api/lari/sessions/{id}/history/events` and the hub), whatever the casing of the code that published the event or of an older stored event (`RunEventWireCasing`); keys inside nested objects (tool arguments, results) are left as stored.

`RunStarted` carries `data.input`, `inputCharacters` and `inputTruncated`, and `RunCompleted` carries the final response as `data.output`, `outputCharacters` and `outputTruncated` (both texts clipped to 4,000 characters; the chat message has the whole answer). A run that ended without a response, and any failed or cancelled run, has no `output`. See [`AgentRunEventType`](../core/agents-and-runs.md#agentruneventtype).

A hook's execution appears as `HookStarted` and `HookCompleted` or `HookFailed` events (`data`: `hookName`, `scope`, `triggerEventType`, `actionType`, `target`, and on the end event `durationMs`, `outcome` and, for a failure, a short redacted `error`). They follow the event that triggered the hook, so a hook of `RunCompleted` reports after the terminal event: the stored history has them, a live subscriber that stops at the terminal event may not. They never carry command text or tool arguments. See [Hook run events](../runtime/hooks-and-placeholders.md#hook-run-events).

### `GET /api/lari/runs/{runId}/artifacts`

The files a CLI run handed back (see [CLI agents, Artifacts](../runtime/cli-agents.md#artifacts)): the records written when the attempt completed successfully. `runId` is the run that produced them (a delegated child has its own).

**Auth:** Authenticated. Only the run's owner or a holder of `lari.runs.manage_all` in the run's tenant.

**Response `200 OK`:** `[{ fileId, name, workspacePath, bytes, sha256, createdAt }]`, oldest first; an empty array when the run has none. `404` when the run does not exist or is not accessible (another user of the tenant, another tenant), or the host has no artifact store.

### `GET /api/lari/runs/{runId}/artifacts/{fileId}`

Streams one artifact.

**Auth:** Authenticated, same rule as the list.

**Response `200 OK`:** the file content with `Content-Type: text/plain; charset=utf-8`, `Content-Disposition: attachment; filename=...`, `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`, whatever the file's extension. `404` when the run is not accessible, the `fileId` was not recorded for this run (even if the file exists in the store for another run or user), or the file has expired (artifacts follow `Runtime:Tools:UploadRetentionHours`, 24 hours by default).

---

## Admin — Run history (`/api/admin/runs`)

The run history across the users of the tenant, for the Administration, Governance, Runs screen. Both routes need the permission `lari.runs.read_all` (the built-in Administrator profile holds it; a custom profile can too)
(granted to the first administrator at registration and by default to no one else; an install created before the permission existed has to grant it, there is no backfill: an administrator
who holds `lari.system.configure` adds it to the user). A caller without it gets `403` with `code: "permission_required"`. The tenant is always the caller's; the route never crosses tenants.

### `GET /api/admin/runs`

The same filters, sort, paging, count modes, errors and row fields as [`GET /api/lari/runs`](#get-apilariruns), plus the query parameter `userId` (the runs of one user), and every row carries its `owner` (`id`, display `name`, `deleted` when the account no longer exists).

Every successful list request writes **one** security audit entry, `RunHistoryListed` (identifier `runs-history`, the administrator as the user, a detail like `{"filters":["q","agentName"],"returned":50}`): the names of the filters that were set and how many runs came back, never the runs or the filter values. An audit store that fails fails the request.

### `GET /api/admin/runs/filters`

One cheap call that fills the filter controls: the agents and the users seen in a window, with their run counts.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `from`, `to` | the last 30 days, open end | The window of runs counted |
| `q` | none | Narrows the agents by the start of their stored name and the users by the start of their display name, email or user name (the type-ahead boxes read the rest of a capped list here), 100 characters at most |

```json
{
  "agents": [ { "id": "3f2a9c1d-...", "name": "Billing agent", "deleted": false, "shortId": "3f2a9c1d", "runs": 120 } ],
  "users": [ { "id": "u-1", "name": "Ana Souza", "deleted": false, "runs": 80 } ],
  "states": ["Created", "Queued", "Running", "WaitingForApproval", "Completed", "Failed", "Cancelled", "TimedOut"],
  "truncated": false, "agentsTruncated": false, "usersTruncated": false,
  "from": "2026-10-27T12:00:00Z", "to": null
}
```

Each list holds the top 100 by run count; `truncated` is true when more exist. An agent is labelled by the same rule as in the run list (current name, else the stored name with `deleted: true`, else `name: null`).

## Sessions (`/api/lari/sessions`)

### `GET /api/lari/sessions`

List sessions for the current user.

**Auth:** Authenticated

**Response `200 OK`:** `ChatSession[]`

### `POST /api/lari/sessions`

Create a new empty session.

**Auth:** Authenticated

**Request body:**
```json
{
  "title": "My session",
  "agentId": "019fa..."
}
```

`title` and `agentId` are optional. An `agentId` that names no agent visible to the caller's tenant (unknown, or another tenant's) is refused with `404` and `{ "message": "Agent not found." }`; no session is created. The request record also declares `tenantId`, but the controller ignores it: the session is always created for the caller's claim-derived tenant and user.

**Response `201 Created`:** `ChatSession`, with a `Location` header pointing to the history route of the new session. `404` for an unknown `agentId` (above).

### `PATCH /api/lari/sessions/{id}`

Rename a conversation. Only the title changes: the messages, the usage and cost totals, the default agent and the metadata are kept, and a rename that races a running turn cannot overwrite its usage (the stores set the title atomically). Like the other session routes it writes no security audit record.

**Auth:** Authenticated. The session must belong to the caller's tenant and user (ownerless legacy sessions are also renamable within their tenant). `404` otherwise, for an unknown id too.

**Request body:**
```json
{ "title": "Quarterly budget review" }
```

`title` is trimmed and must have 1 to 120 characters. A missing, empty or blank title is refused with `400` and `{ "message": "The conversation name cannot be blank." }`, and a longer one with `400` and `{ "message": "The conversation name can have at most 120 characters." }`; nothing changes.

**Response `200 OK`:** the updated `ChatSession`. `400` for a refused title, `404` as above.

### `GET /api/lari/sessions/{id}/history`

Get message history for a session. Only `user` messages with text and `assistant` messages with text or structured content (a pending tool call must survive a browser reload) are returned.

**Auth:** Authenticated. The session must belong to the caller's tenant and user; ownerless legacy sessions are also visible within their tenant. `404` otherwise.

**Response `200 OK`:**
```json
[
  {
    "id": "...",
    "role": "user",
    "content": "Hello",
    "createdAt": "2026-07-27T10:00:00Z",
    "runId": "019fc...",
    "attachments": []
  },
  {
    "id": "...",
    "role": "assistant",
    "content": "Hello! How can I help?",
    "createdAt": "2026-07-27T10:00:01Z",
    "runId": "019fc...",
    "attachments": []
  }
]
```

`runId` links a turn to its run so a client can load that run's trace. `attachments` lists the files of a user turn (`fileName`, `fileId`, `sizeBytes`, `lineCount`, `contentType`).

A user turn that was too long for the model and was saved as a file has a `largeInput` object, and its `content` is only the preview (the first `Lari:Chat:PreviewCharacters` characters), never the full text:

```json
"largeInput": { "fileId": "0a1b...", "fileName": "message-20261125-163744-4f49954b.txt", "characters": 200000,
                "lines": 4000, "approxTokens": 50000, "previewCharacters": 1500, "delivery": "File", "expired": false }
```

`delivery` is `File` (the agent can read it), `PreviewOnly` (the agent had no file tool in that run), `CliAttachment`, or `Expired` (the saved file was removed by the retention; `expired` is then `true`). It is the delivery the agent of that turn got, recorded with the message. Messages that were not saved have no `largeInput`; a short message that merely quotes a notice is an ordinary message.

### `GET /api/lari/sessions/{id}/large-inputs/{fileId}`

The text of a message saved as a file: what the user wrote, with line endings normalized to `LF` and lines longer than `Lari:Chat:MaxLineCharacters` wrapped (the saved file is the only copy). The host compares the file with the SHA-256 recorded when it was saved.

**Auth:** Authenticated, the session owner only. `404` for another user's or tenant's session, an unknown or expired `fileId`, or a host without the store; the body is `{ "code": "large_input_not_found", ... }`.

**Response `200 OK`:** `{ "fileId": "...", "characters": 200000, "text": "...", "modifiedSinceSent": false }`. `modifiedSinceSent` is `true` when the file changed after it was saved (the write tools refuse that folder and the file is read-only, so only a process with direct disk access can do it); the text returned is then the current content. The text can be up to `Lari:Chat:MaxInputCharacters` characters; clients should fetch it on demand (the chat does when "Show more" is pressed, shows at most 200,000 characters of it and offers a download of the whole text).

Saved messages are removed with the conversation (`DELETE /api/lari/sessions/{id}`) and expire `Lari:Chat:LargeInputRetention` (30 days) after the session was last used.

### `GET /api/lari/sessions/{id}/history/events`

Every `AgentRunEvent` of every run in the session, from the durable event store, in one bounded request. The shared frontend folds it through the same reducer as live SignalR events so a reloaded conversation shows the same tool-call and delegation detail.

**Auth:** Authenticated, same ownership rule as the history route.

**Query parameters:**

| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `limit` | int | 5000 | 1–5000; other values return `400` |

**Response `200 OK`:** `AgentRunEvent[]`. `404` when the session is not accessible.

### `DELETE /api/lari/sessions/{id}`

Delete a session and its messages. When the session had an external CLI session (resume enabled), its record and private directory are removed too.

**Auth:** Authenticated. The session must belong to the caller's tenant and user; ownerless legacy sessions are also removable within their tenant.

**Response `204 No Content`**

---

## Approvals (`/api/lari/runs/{runId}/approvals`)

### `POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve`

Approve a pending tool call and start the run continuation in the background. Approving a call whose live descriptor is `Privileged` (or whose descriptor no longer resolves) additionally needs `lari.tools.privileged` (`PrivilegedApprovalPolicy`; the built-in Administrator and Operator profiles hold it); rejecting does not. The decision is written to the security audit trail (`ToolApprovalGranted`).

**Auth:** Authenticated — must be the run's owner or hold `lari.runs.manage_all` (`404` when the run is not accessible, `403` when a privileged approval lacks the permission)

**Response `200 OK`:**
```json
{ "message": "Tool call approved; run continuation started." }
```

`400` for a blank tool call id or a decision the runtime refuses, `409` when the run is not waiting for that call.

For a [CLI agent](../runtime/cli-agents.md#durable-approvals) run that paused for a typed workspace operation, `toolCallId` is the id of the CLI approval (the `toolCallId` of its `ApprovalRequested` event). The decision is recorded on the approval and on the run, and the continuation is a new CLI attempt on the same run; it makes no difference to the response. An approval that expired while the run waited ends the run `Failed` and answers `409`.

### `POST /api/lari/runs/{runId}/approvals/{toolCallId}/reject`

Reject a pending tool call.

**Auth:** Authenticated — must be the run's owner or hold `lari.runs.manage_all`

**Query parameters:**
| Parameter | Type | Description |
| --- | --- | --- |
| `reason` | string? | Rejection reason |

**Response `200 OK`:**
```json
{ "message": "Tool call rejected; run continuation started." }
```

### `POST /api/lari/runs/{runId}/approvals/resume`

Resume a run that is waiting for approval. Events are published via `IRunEventBus`. The state is checked before the background resume starts, so a run that is not paused is reported instead of failing unobserved.

**Auth:** Authenticated — must be the run's owner or hold `lari.runs.manage_all`

**Response `200 OK`:**
```json
{ "message": "Resume process started." }
```

`409` with `{ "message": "Run is not waiting for approval." }` when the run is in any other state.

---

## CLI Agent Approvals (`/api/lari/cli-approvals`)

Decisions on operations a [CLI agent](../runtime/cli-agents.md) asked to run (workspace writes and allowlisted commands). The routes answer `404` when no `ICliApprovalStore` is registered. Members see and decide their own requests; administrators see and decide every request in the tenant. Each decision is written to the security audit trail.

### `GET /api/lari/cli-approvals`

Lists the caller's requests (all tenant requests for an administrator), newest first, with expiry already applied.

**Auth:** Authenticated

**Response `200 OK`:**
```json
[
  {
    "id": "5f0c2a52-6a54-4c1d-9d51-3b3a0c0e7a10",
    "operation": "write_file",
    "summary": "write notes.txt (12 bytes)",
    "state": "pending",
    "userId": "u-1",
    "createdAt": "2026-11-14T10:00:00+00:00",
    "expiresAt": "2026-11-14T11:00:00+00:00",
    "decidedBy": null,
    "sessionId": "0e5c7a52-1d44-4c0b-8f26-6a1b2c3d4e5f"
  }
]
```

`state` is one of `pending`, `approved`, `rejected`, `revoked`, `expired` or `consumed`. Arguments are never stored or returned, only their hash internally and a short summary.

### `POST /api/lari/cli-approvals/{id}/approve`, `.../reject`, `.../revoke`

Approve or reject a pending request, or revoke a pending or approved one so it can no longer be consumed.

**Auth:** Authenticated

**Response `200 OK`:** when the run that asked is waiting in `WaitingForApproval` on this approval, the decision is made on that run and the run continues: `{ "id": "...", "state": "approved", "resumed": true }` (`"rejected"` for a rejection). Otherwise: `{ "id": "...", "state": "approved", "resume": { "sessionId": "...", "input": "..." } }`, where `resume` is `null` for a rejection, a revocation or a request whose session is not a Lari chat session. `404` when the request does not exist for the caller; `409` when it is no longer pending (or, for revoke, neither pending nor approved), or when the run refuses the decision (for example the approval expired, in which case the run is ended).

An approval is single-use: the agent's identical request that follows consumes it exactly once. A different argument, user, session or tenant never consumes it. A CLI run that asks for an approval waits in `WaitingForApproval` (its `ApprovalRequested` event carries the approval id as `toolCallId` and a `summary`, never the arguments); deciding here resumes the same run with a new attempt, so a client follows the run's events and no second request is needed (`resumed: true`). When no run waits (the run already ended, or the approval was created without one), the response carries the legacy `resume` request: post `resume.input` to [`POST /api/lari/runs`](#runs-apilariruns) with `resume.sessionId` and the agent in use, and that continued run repeats the operation and consumes the approval.

---

## Approvals inbox (`/api/lari/approvals`)

A read-only, cross-run view for the Approvals screen. It adds **no decision path**: a decision is the same call the chat and the run trace make, `POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve` or `.../reject?reason=`, so it has the same effect (the run continues in the background, the tool runs once, the result goes back to the model, the answer is stored in the chat session, and the audit entry names the deciding user) whether or not a chat tab is open. Access follows those endpoints: an administrator sees every run of the tenant, any other user the runs they own; another tenant's runs never appear. A decision answers `403` for a privileged tool without `lari.tools.privileged` (`canApprove` is `false` in the list), `404` when the run is not the caller's, `409` when the call is no longer waiting (already decided, expired, or the run moved on).

### `GET /api/lari/approvals/pending`

Query: `agentId`, `tool` (name contains), `risk` (`ReadOnly`, `Write`, `Destructive`, `Privileged`), `limit` (1 to 100, default 25), `offset`. The newest 500 waiting runs are scanned and listed oldest first. **Response:** `{ "total", "truncated", "limit", "offset", "items": [{ "runId", "rootRunId", "sessionId", "agentId", "agentName", "toolCallId", "toolName", "risk", "kind", "argumentsSummary", "requestedBy", "requestedAt", "expiresAt", "requiresPrivilege", "canApprove" }] }`. `canApprove` is false for a privileged call when the caller lacks `lari.tools.privileged` or is the user who started the run (the runtime refuses a privileged call decided by its requester with `409`). `kind` is `tool` (a model tool call) or `cli` (an operation an external CLI agent asked to run; its `toolCallId` is the approval id and `expiresAt` is set; deciding it through the run endpoints resumes the run with a new attempt, exactly as `POST /api/lari/cli-approvals/{id}/approve` does for a waiting run). `argumentsSummary` is one line of `name=value`: values of fields whose name looks sensitive (password, secret, token, api key, authorization, credential, private key, cookie, bearer, signature) are `***`, long values and nested documents are cut, and the whole line is at most 400 characters; a CLI operation shows its summary, never arguments. Tool-call approvals have no expiry (`expiresAt` is `null`).

### `GET /api/lari/approvals/history`

Query: `decision` (`approved` or `rejected`), `agentId`, `tool`, `decidedBy` (administrators only), `from`, `to`, `limit`, `offset`. Read from the security audit trail (`ToolApprovalGranted` and `ToolApprovalRejected`), newest 200 decisions; an administrator sees every decision of the tenant, any other user their own. **Response:** `{ "total", "truncated", "items": [{ "runId", "sessionId", "agentId", "agentName", "toolCallId", "toolName", "risk", "argumentsSummary", "requestedBy", "decision", "decidedBy", "decidedAt", "reason" }] }`. The `toolName` and `risk` are the ones the decision recorded in the audit entry (`Run {id}: tool call {callId} approved. Tool: {name} Risk: {risk}.`, the name without whitespace and at most 128 characters, the risk `Unknown` when the tool had no descriptor), so they stay when the run is gone and the `tool` filter needs no run lookup; an entry written before they were recorded has `null` for both. The `argumentsSummary` is still read from the run's `ApprovalRequested` event, so it is `null` when the run or its events no longer exist, and `sessionId` comes from the run (the chat opens on it at `/chat/{sessionId}`). A rejection's `reason` is recorded after the tool and risk (`... Reason: ...`, at most 500 characters).

---

## Background actions (`/api/lari/approvals/background`)

The durable actions of tools declared `ExecutionMode = Background` (see [Background tools](../runtime/background-tools.md) for the model, the states, the guarantees and the configuration). The model gets an action id in the turn that called the tool; these routes are how a person decides and watches it. **Deciding an action does not resume any run:** approving clears it for the background executor, which runs it later. Access follows the inline approvals: an administrator reaches every action of the tenant, any other user the actions they requested; an action outside that scope, another tenant's action, an unknown id and a malformed id all answer `404`. Approving a privileged tool needs `lari.tools.privileged` (`403` otherwise) and cannot be done by the user who requested the action (`409`, as for an inline call); denying and cancelling never need either. Every decision records `decidedBy`, writes a security audit entry (`BackgroundActionApproved`, `BackgroundActionRejected`, `BackgroundActionCancelled`) and publishes a run event.

### `GET /api/lari/approvals/background`

Query: `view` (`pending` lists `PendingApproval`, `history` every other status), `status` (one or several names separated by commas: `PendingApproval`, `Approved`, `Running`, `Succeeded`, `Failed`, `Rejected`, `Expired`, `Cancelled`; it overrides `view`), `tool` (name contains), `agentId`, `limit` (1 to 100, default 25), `offset`. Newest first. A value that is not valid is `400`. **Response:** `{ "items": [ActionDto], "hasMore", "limit", "offset" }`.

`ActionDto`: `id` (`bga_` and 22 characters), `kind` (`"background"`), `status`, `toolName`, `risk`, `annotation`, `argumentsSummary` (one line of `name=value` with sensitive values `***`, at most 400 characters), `agentId`, `agentName`, `runId`, `rootRunId`, `sessionId`, `requestedBy`, `requestedAt`, `expiresAt`, `requiresApproval`, `decidedBy`, `decidedAt`, `decisionReason`, `startedAt`, `finishedAt`, `attempts`, `result` (redacted, at most `MaxResultCharacters`), `resultTruncated`, `resultReference` (a tool-output file path when the output was large), `error`, `errorCode`, `requiresPrivilege`, `canApprove` (pending and the caller may approve it) and `canCancel` (pending, or approved and not started). The full arguments are never returned.

### `GET /api/lari/approvals/background/{actionId}`

**Response `200 OK`:** `{ "action": ActionDto, "timeline": [{ "event", "at", "detail", "by" }] }` with the events `requested`, `approved` (or `cleared` when no approval was needed, `denied`, `cancelled`), `started` (with the attempt number after a retry) and `succeeded`, `failed` or `expired`. `404` when the action is not in the caller's scope.

### `POST /api/lari/approvals/background/{actionId}/approve`

No body. Moves `PendingApproval` to `Approved`; the executor picks it up. **`200`** `{ "message", "action": { "id", "status" } }`, `403` for a privileged tool without the permission, `404`, `409` when the action is not pending any more (already decided, expired, cancelled) or changed while it was being decided.

### `POST /api/lari/approvals/background/{actionId}/deny`

Body `{ "reason": "..." }`, **required** (`400` when missing or blank). Moves `PendingApproval` to `Rejected`; the tool never runs and the model sees `Rejected` with the reason when it asks. `200`, `404`, `409`.

### `POST /api/lari/approvals/background/{actionId}/cancel`

Optional body `{ "reason": "..." }`. Moves `PendingApproval` or `Approved`-not-started to `Cancelled`. `409` when the executor already started it or it has finished: an action in flight is not interrupted from the API.

---

## User Memories (`/api/lari/memories`)

Lists and erases the long-term memories of a user. Every user may act on their own memories; an administrator may act on any user of the tenant with `?userId=`. A non-administrator who names another user receives `403`. The routes answer `404` when no `IMemoryService` is registered.

### `GET /api/lari/memories`, `GET /api/lari/memories?userId={id}`

Lists live memories as `[{ "id", "excerpt", "createdAt", "sessionId", "runId", "category", "tiers" }]`, newest first. The excerpt is the audit excerpt, not the full memory content.

### `DELETE /api/lari/memories`, `DELETE /api/lari/memories?userId={id}`

Deletes every live memory of the user from every memory backend. **Response `200 OK`:** `{ "deleted": 2 }`. The audit excerpts of the deleted memories are redacted to `[deleted]`, and the user's memory-search audit entries keep their metadata (time, strategy, scores) but their query excerpt becomes `[redacted]`, also when the user had no memories.

### `GET /api/lari/memories/browse` (administrators only)

Query: `userId`, `agentId`, `sessionId`, `runId`, `category` (the category the memory was saved with, case-insensitive), `tier` (`FullText`, `Vector` or `Graph`; `400` for another value), `q` (case-insensitive text in the excerpt), `from`, `to`, `limit` (1 to 100, default 25), `offset`. Lists the live memories of every user of the tenant, newest first, from the newest 1,000 audit entries (of the tenant, or of `userId`). **Response:** `{ "total", "truncated", "limit", "offset", "items": [{ "id", "userId", "excerpt", "createdAt", "sessionId", "runId", "agentId", "category", "tiers" }] }`. `category` is the category the memory was saved with and `tiers` the memory tiers it was written to (`FullText` always, `Vector` and `Graph` while their storage module was active); both are `null` for a memory saved before the audit entry recorded them, and such a memory does not match a `category` or `tier` filter. A non-administrator receives `403`. Retention is set by the memory policy.

### `GET /api/lari/memories/graph`

The caller's own memory graph: the same query and response as [`GET /api/admin/memory/graph`](#admin--memory-graph-apiadminmemorygraph), with no permission beyond being signed in. `userId` of another user needs `lari.memories.read_all` (audited).

### `GET /api/lari/memories/export`

The caller's memories (up to 1,000, newest first: `id`, `content`, `category`, `tags`, `createdAt`, `sessionId`, `runId`) together with the graph derived from them (`graph`: per memory its extraction state, entities and relations with their evidence quotes; empty when no graph store is active). Query `userId` exports another user's data and needs `lari.memories.read_all`; that export is audited as `MemoryExported`. Deleting a memory (or all of a user's memories) removes its graph nodes, edges, quotes and extraction jobs as well.

### `DELETE /api/lari/memories/{memoryId}`

Deletes one memory from every backend. An administrator may delete any memory of the tenant, any other user only their own; a memory that does not exist, is already deleted, belongs to another tenant, or is not the caller's answers `404`. **Response `200 OK`:** `{ "deleted": 1 }`.

### `POST /api/lari/memories/delete`

Body `{ "ids": ["..."] }` (1 to 100 ids). Deletes each id under the rule above. **Response `200 OK`:** `{ "deleted", "skipped" }`; `400` for an empty or oversized list. The memory content is never written to a log.

---

## Admin — Memory graph (`/api/admin/memory/graph`)

The memory graph of a user, for Administration, Memory, Graph. The routes need `lari.knowledge.manage` (the Memory screen). Every user sees **their own** graph: `userId` defaults to the caller, and naming another user needs `lari.memories.read_all`, otherwise `403` with `{ "code": "permission_required", "permission": "lari.memories.read_all" }`. Every view of another user's graph, node, memory, user list or export writes one security audit entry (`MemoryGraphViewed`, `MemoryGraphMemoryRead`, `MemoryExported`; who, which user, the mode and the **names** of the filters that were set, never their values or any text) and fails the request when the audit store fails. Tenant and user always come from the caller's token, so an id that belongs to another user answers `404`. Reads are limited to 120 requests a minute per tenant and user (`Lari:RateLimiting:MemoryGraph:PermitPerMinute`); the retry and the extraction preview to 6 a minute (`Lari:RateLimiting:MemoryGraphWrite:PermitPerMinute`).

There are two modes. `mode=map` (the default) is drawn from the memory audit store and needs no extraction and no graph storage module: the user, their live memories and the categories, tags and agents that group them. `mode=entities` is the graph extracted from the memories (people, places, organisations and the relations between them, each with the quote that backs it); it needs `Memory:Graph:Enabled` to have produced data and a graph storage module, and answers `409 { "code": "graph_store_unavailable" }` without one. Memories saved before the extraction was turned on have no entities: there is no backfill.

### `GET /api/admin/memory/graph`

Query: `mode`, `userId`, `agentId` (a GUID), `category`, `tags` (comma separated), `entityType`, `relationTypes` (comma separated), `from`, `to`, `minConfidence` (0 to 1), `verifiedOnly`, `q` (at most 100 characters), `maxNodes` (1 to 300, default 150), `maxEdges` (1 to 900, default 450). **Response `200 OK`:** `{ "mode", "userId", "nodes", "edges", "totals", "truncated", "extractorVersion" }`. A node is `{ "id", "kind", "label", ... }` where `kind` is `user`, `memory`, `category`, `tag` or `agent` (map) or `user`, `memory` or `entity` (entities, with `type`, `mentions`, `memoryCount`, `confidence`, `aliases`). An edge is `{ "id", "source", "target", "kind" }`; a relation edge also has `type`, `evidenceCount`, `confidence`, `verified` and `polarity` (`affirmed` or `negated`: a statement the memory denies, such as "does not live in Porto", is kept with negative polarity and drawn in another style; hypothetical and planned statements are never stored), and an edge with `hint: true` is a possible duplicate (two names that may be one entity), drawn dotted and never merged. `truncated` is true when a cap or the scan limit cut the picture. `400` with a `code` (`invalid_mode`, `invalid_limit`, `invalid_period`, `invalid_text`, `invalid_confidence`) for a bad parameter.

### `GET /api/admin/memory/graph/status`

`{ "extractionEnabled", "hostEnabled", "policySwitch", "extractorVersion", "graphStore", "entitiesAvailable", "recallEnabled", "canReadOtherUsers", "extraction", "verification", "minConfidence", "minConfidenceSource", "jobs": { "Pending": 0, "Done": 12, ... } }`. The job counts are the whole tenant's, counts only.

`extractionEnabled` is the effective value: the host switch is on and the tenant policy does not turn the extraction off. `hostEnabled` is the host switch alone and `policySwitch` is `inherit`, `on` or `off` (the tenant policy). `extraction` is `{ "provider", "model", "source" }` and `verification` is `{ "mode", "modeSource", "inheritsExtraction", "target": { "provider", "model", "source" } }`; `source` is `policy` (the tenant memory policy), `host` (`Memory:Graph:*`) or `tenant-default` (the default chat provider of the tenant). A `model` of `null` means the default model of the provider. `minConfidence` and `minConfidenceSource` follow the same rule.

### `GET /api/admin/memory/graph/users` (`lari.memories.read_all`)

Query: `q`, `limit` (1 to 100, default 25), `offset`. The users that have a graph, `{ "limit", "offset", "items": [{ "userId", "memories", "entities", "relations" }] }`. Audited.

### `GET /api/admin/memory/graph/nodes/{nodeId}`

Query: `userId`, `neighbours` and `evidence` (1 to 100, default 25 each). One entity with its neighbours (`via`, `direction`, `evidenceCount`, `polarity`) and the evidence behind it: the verbatim quote, its character offsets in the memory, the confidence and how it was located. `404` when the node is not in the graph of that user.

### `GET /api/admin/memory/graph/memories/{memoryId}`

Query: `userId`. `{ "memoryId", "userId", "content", "category", "tags", "createdAt", "graph" }`: the full memory when a memory backend can read it by id, and what the graph holds about it (extraction state, entities and relations with their quotes). `404` when it is not that user's. Reading another user's memory this way is audited as `MemoryGraphMemoryRead`.

### `GET /api/admin/memory/graph/jobs`

Query: `userId`, `state` (comma separated: `Pending`, `Running`, `Done`, `Empty`, `Failed`, `Dead`, `SkippedBudget`, `SkippedDisabled`), `limit` (1 to 100), `offset`, `all`. The extraction jobs of the caller, or of the named user (`lari.memories.read_all`), or of the whole tenant with `all=true` (`lari.memories.read_all`). A job carries the attempts, the next attempt and an `errorCode` (`invalid_answer`, `provider_error`, `timeout`, `store_unavailable`, `budget`, `disabled`; never text from the model or the memory). Failed and dead jobs are kept 7 days (`Memory:Graph:Retention:FailedJobDays`) and then purged.

### `POST /api/admin/memory/graph/jobs/retry`

Body `{ "jobIds": ["..."], "userId": null, "all": false }`. Puts failed, dead and skipped jobs back to pending (at most 1000): the listed ids, or with `all` every one of the user (of the tenant when the caller has `lari.memories.read_all` and names no user). Without `lari.memories.read_all` only the caller's own jobs are touched. `{ "queued": 3 }`. Audited as `MemoryGraphJobsRetried`. There is no route that re-extracts existing memories.

### `POST /api/admin/memory/graph/extraction/preview`

Body `{ "content": "...", "language": "pt-BR" }` (at most 4000 characters). A dry run: extracts the text with the configured chat client and returns `{ "extractorVersion", "entities", "relations", "stats" }`. Nothing is written and no job is queued; the model call is billed like an extraction (purposes `memory_graph_extraction` and `memory_graph_verification`) and the text is not logged. the response also carries `extraction` (`{ "provider", "model", "source" }`) with what served the call, chosen as described under [Memory graph](../core/budgets-memory-identity.md#memory-graph). `409 { "code": "extraction_disabled" }` while `Memory:Graph:Enabled` is off, `409 { "code": "extraction_disabled_by_policy" }` when the tenant memory policy switched the extraction off; `502` with the error code when the model answer could not be read.

---

## Admin — Graph (`/api/admin/graph`)

Needs `lari.knowledge.manage`; scoped to the caller's tenant. A read-only explorer over the graph store that is active for the tenant (`IGraphStoreResolver`, the "retrieval" capability): the RAG document graph of `Document`, `Chunk` and `Entity` nodes, where an entity is extracted from chunks (`Rag:EntityExtraction`) and linked to them by `MENTIONS`. The client sends a name, a type or an entity id, never a query; page size, offset, text length and the neighbor and source lists are bounded. The store answers through the `IGraphExplorer` port, implemented by the in-memory graph store and by Neo4j; a store without it answers `501`. Memories kept in the graph memory tier are separate nodes and are not shown.

- `GET /api/admin/graph/summary` returns `{ "entities", "relationships" (mentions), "documents", "chunks", "entityTypes": [{ "type", "count" }] }`.
- `GET /api/admin/graph/entities?q=&type=&limit=&offset=` returns `{ "items": [{ "id", "name", "type", "normalizedName", "mentions" }], "limit", "offset", "hasMore" }`, most mentioned first. `limit` 1 to 100, `offset` 0 to 10,000, `q` at most 100 characters, `type` at most 64, no control characters (`400`).
- `GET /api/admin/graph/entities/{entityId}` returns the entity, its `neighbors` (entities mentioned in the same chunks, strongest first, at most 50, each with `sharedChunks`), `totalNeighbors`, its `sources` (at most 50 chunks with `documentId`, `documentTitle`, `chunkId`, `chunkIndex`, a 200-character `excerpt`) and `totalSources`; `404` for an id the tenant does not have. Each source also carries `collectionId` and `vectorPointId` (both `null` when the catalog does not know the document), computed by the controller through the RAG inspection service from the catalog record, so the explorer can link a source to the Graph tab of the RAG screen (`/admin/rag?view=graph&collection=&document=&chunk=`).

---

## Budgets (`/api/lari/budgets`)

### `GET /api/lari/budgets/status`

Get the budget status of the authenticated tenant and user. Among the active budgets that apply (tenant-wide budgets and budgets of this user) the response is the most restrictive one: an exceeded budget first, otherwise the one with the highest `usagePercentage`. When no active budget applies, the response carries a placeholder budget with `isUnlimited: true`.

An agent-scoped budget applies to the runs of that agent only, so it is part of the answer only when the caller names the agent with the optional query parameter `agentId` (an agent id, a GUID in any common spelling; the response then also considers the budgets of that agent). Without it, the endpoint reads the tenant and user budgets, as before. The admin report [`GET /api/admin/budgets/progress`](#get-apiadminbudgetsprogress) lists every active budget with its scope. The chat screen of the reference web host does not call this endpoint.

**Auth:** Authenticated; `401` when the tenant or user claim is missing

**Query:** `agentId` (optional GUID); `400` when it is not a GUID.

**Response `200 OK`:** `BudgetStatus`

```json
{
  "budget": { "id": "...", "limit": 50, "limitType": "Currency", "period": "Monthly", ... },
  "currentUsage": 12.50,
  "isExceeded": false,
  "remaining": 37.50,
  "usagePercentage": 0.25,
  "isAlert": false
}
```

`isAlert` is true when the budget is not exceeded and `usagePercentage` has reached the budget's `alertThreshold`. See [Billing and pricing](../core/billing-and-pricing.md#budgets) for the budget model.

---

## File Upload (`/api/fileupload`)

### `POST /api/fileupload/parse`

Parse an uploaded file, persist the original bytes for the current user, and
stage a UTF-8 extracted-text copy that the agent file tools can search and read.

**Auth:** Authenticated user (the upload is scoped to the current tenant and user)

**Request:** `multipart/form-data`

| Field | Type | Description |
| --- | --- | --- |
| `file` | IFormFile | The file to parse (max 25 MiB) |

**Supported formats:** PDF, Word (.docx), Excel (.xlsx, .xls), text (.txt), Markdown (.md, .markdown), CSV, JSON, and HTML. Text, Markdown, CSV, JSON, and HTML are read as raw UTF-8 text; supported document formats use their parser. See [Documents and OCR](../documents/index.md#formats-and-extraction-paths) for the distinction.

**Response `200 OK`:**
```json
{
  "fileId": "019f...",
  "fileName": "document.pdf",
  "contentType": "application/pdf",
  "relativePath": "uploads/<tenant>/<user>/<id>.pdf",
  "readablePath": "uploads/<tenant>/<user>/<id>.extracted.txt",
  "sizeBytes": 123456,
  "lineCount": 842,
  "content": "Extracted text content for small files...",
  "contentOmitted": false,
  "attachmentCount": 0,
  "metadata": { ... }
}
```

A file the parsers cannot read answers `400` with `{ "code": "document_malformed", "message": "..." }`.

`sizeBytes` is the original upload size; `lineCount` is the logical line count
of the extracted text. The `readablePath` is the path that should be used with
`read_file`, `find_in_file`, and `grep_search`. For large extracted content,
`content` is omitted and returned as a bounded `contentPreview`; the run should
send the `fileId` in `fileContents` so the agent can search the staged file.

The returned `fileId` can be sent in `fileContents[].fileId` when creating a
run. **This is the supported way for an API client to place a file in the session workspace for the agent tools to read** (there is no separate "write into the workspace" route): the upload stages the file for the user, and starting a run with its `fileId` *moves* it into the workspace of that run's session, where `read_file`, `find_in_file` and `grep_search` can open it by its `readablePath`/`relativePath`. Because the file is moved, a `fileId` belongs to one session afterwards; upload the file again for another session. Content that a CLI agent produces in its own workspace is not reachable by this route (see [CLI agents](../runtime/cli-agents.md#attachments-citations-and-delegation)). The runtime validates tenant/user ownership, injects the safe working
directory path plus byte/line metadata into the run context, and leaves the
actual reading to the authorized `read_file`, `find_in_file` and `grep_search`
tools. For extracted text larger than 64,000 characters, `content` is omitted
and `contentPreview` is returned instead.

**Errors:**
- `400` — No file, unsupported extension, or a mapped parser validation failure (including `ZipBombGuard` rejection)
- `413` — Request exceeds the 25 MiB limit
- `500` — Unanticipated parser or OCR failure; logged server-side with a generic response

---

## Admin — System Settings and Users (`/api/admin`)

Every route needs the permission of its area (the overview table above lists them): `lari.system.configure` for the settings, `lari.profiles.manage` for the users, `lari.agents.manage` for agents and tools, `lari.billing.manage` for budgets, `lari.knowledge.manage` for the memory policy. A caller without it gets `403` with `{ "message", "code": "permission_required", "permission": "..." }`. The sections for [Access profiles](#admin--access-profiles-apiadminaccess-profiles) and the [permission catalogue](#get-apiadminpermissions) follow this one.

### `GET /api/admin/settings`

Get system settings for the tenant.

**Response `200 OK`:**
```json
{
  "tenantId": "default",
  "selfRegistrationEnabled": true,
  "passwordRegistrationEnabled": true,
  "googleAuthenticationEnabled": false,
  "gitHubAuthenticationEnabled": false,
  "defaultProfileIds": ["viewer"],
  "defaultAgentId": "019fa...",
  "defaultAgentName": "DefaultAgent",
  "defaultAgentDisplayName": "DefaultAgent",
  "contextSettings": {
    "enabled": true,
    "includeRoutingCatalog": true,
    "includeRagCollections": true,
    "includeWorkspaceInventory": true,
    "includeRetrievalGuidance": true
  },
  "presentation": { "locale": "en-US", "currency": null, "timeZone": "UTC" },
  "updatedAt": "...",
  "googleConfigured": false,
  "gitHubConfigured": false
}
```

`defaultAgentId`, `defaultAgentName` and `defaultAgentDisplayName` are `null` until a default agent is chosen. `googleConfigured` and `gitHubConfigured` report whether the host holds a client id and secret for the provider.

### `PUT /api/admin/settings`

Update system settings. The tenant is taken from the claim, never from the body.

**Request body:**
```json
{
  "selfRegistrationEnabled": true,
  "passwordRegistrationEnabled": true,
  "googleAuthenticationEnabled": false,
  "gitHubAuthenticationEnabled": false,
  "defaultProfileIds": ["viewer"],
  "defaultAgentId": null,
  "contextSettings": null,
  "presentation": null
}
```

`defaultProfileIds` are the access profiles a new account receives at registration (replaces `defaultRoles` and `defaultPermissions`; the type is closed, so the old members are a `400`). The list is trimmed and de-duplicated; omitted keeps the stored value and an empty list falls back to `["viewer"]`. Changing it, or `selfRegistrationEnabled`, needs `lari.profiles.manage` in addition to `lari.system.configure` (`403 permission_required`; saving other settings with both unchanged does not). A profile that holds a governance permission is refused (`400 governance_not_allowed_as_default`, body `profileId`, `permission`). Every profile must exist (`400 unknown_profile`), at most 10 (`400 too_many_profiles`), `administrator` is refused (`400 administrator_not_allowed_as_default`), and a profile added to the defaults must hold only permissions the caller holds (`403 grant_not_allowed`). `defaultAgentId`, `contextSettings` and `presentation` are optional: omitting `contextSettings` or `presentation` keeps the stored value, while omitting `defaultAgentId` clears the default agent.

**Response `200 OK`:** Updated settings (same shape as `GET`)

**Errors:**
- `400` — enabling Google or GitHub sign-in while the host has no client id and secret for it; a `defaultAgentId` that is unknown, disabled or from another tenant; an invalid `presentation` (`application/problem+json`)

### `GET /api/admin/context-settings`

Read the tenant's DefaultAgent context settings (`DefaultAgentContextSettings`): which context blocks the built-in orchestrator's dynamic placeholders (`defaultAgent.routingContext`, `defaultAgent.ragCollections`, `defaultAgent.workspaceContext`, `defaultAgent.contextGuidance`) may produce. See [Built-in DefaultAgent orchestration](../runtime/default-agent-orchestration.md#routing-and-prompt-context).

**Response `200 OK`:**
```json
{
  "enabled": true,
  "includeRoutingCatalog": true,
  "includeRagCollections": true,
  "includeWorkspaceInventory": true,
  "includeRetrievalGuidance": true
}
```

All five flags default to `true`.

### `PUT /api/admin/context-settings`

Replace the context settings with the posted object (same shape as above; an omitted flag takes its default `true`). **Response `200 OK`:** the stored settings.

### `GET /api/admin/presentation-settings`

Read the tenant's presentation settings: `{ "locale": "en-US", "currency": null, "timeZone": "UTC" }`. See [Tenant locale, currency and time zone](../administration/index.md#tenant-locale-currency-and-time-zone).

### `PUT /api/admin/presentation-settings`

Replace the presentation settings. The body replaces the whole value, so an omitted field returns to its default (`en-US`, no currency, `UTC`).

**Request body:** `{ "locale": "pt-BR", "currency": "BRL", "timeZone": "America/Sao_Paulo" }`

**Response `200 OK`:** the normalized values. **`400`** with `application/problem+json` (`title` "Invalid presentation settings", `detail` and `message` naming the field) for a locale that is not a known BCP-47 tag, a currency that is not in the built-in ISO 4217 list, or a time zone the host does not know.

### `GET /api/admin/users`

List all user profiles for the tenant. Needs `lari.profiles.manage`.

**Response `200 OK`:** `UserAccessProfile[]`. `profileIds` and `profiles` (`{ id, name, builtIn }`) are what the user holds; `roles` (names of the built-in profiles held) and `permissions` (the union of the profiles plus the host-level grants of the membership) are the **effective** values, read-only.

### `PUT /api/admin/users/{userId}`

Update a user's active state and the access profiles the user holds (the whole list is replaced). Needs `lari.profiles.manage`. Direct per-user permissions no longer exist: every tenant-level permission comes from a profile.

**Request body:**
```json
{
  "isActive": true,
  "profileIds": ["developer", "apf_01J9ZK3Q7M2V8X4N6B5C1D0E9F"],
  "version": 1795823019806
}
```

`isActive` and `profileIds` are required: a body without either is `400 required_field` (body `fields`), so a client that omits one cannot deactivate a user or empty their profiles by accident. The type is closed: `roles` or `permissions` in the body is a `400`. `version` is the value the user listing returned (`GET /api/admin/users`, the membership's last update in Unix milliseconds, `0` for a user without a membership); when given and not current the change is refused with `409 version_conflict` (body `currentVersion`), and the client reloads. The change writes the membership and only the account's active flag: it never overwrites the password hash, the MFA material or the external logins. At most 10 profiles per user (`400 too_many_profiles`); every id must exist in the tenant (`400 unknown_profile`, body `profileIds`).

**Rules** (the caller is judged by their own effective permissions):
- A profile **added** to the user must hold only permissions the caller holds (`403 grant_not_allowed`, body `profileId`, `permission`, `reason`: `not_held` or `restricted_grant`). Profiles the user already held and that stay are not re-checked; removing a profile is always allowed.
- A caller cannot deactivate themselves or remove their own Administrator profile (`400 cannot_change_own_access`).
- The target is checked too: every profile the user would lose (all of them when deactivating) and, when deactivating, every host-level permission the user holds must be held by the caller, otherwise `403 profile_more_powerful` (body `profileId`, `permission`). A caller with only `lari.profiles.manage` cannot deactivate an administrator.
- The change may not leave the tenant without an active user holding `administrator` (`409 last_administrator`; `503 admin_guard_unavailable` when the check cannot be made safely).

**Response `200 OK`:** Updated `UserAccessProfile`

### `GET /api/admin/agents`

List all agents visible to the tenant (including system-shared agents). A system-shared agent is **defined by the host** (the DefaultAgent, an agent registered in code); the tenant's customization of it, if any, is already merged into the item (see [Host-defined agents](#host-defined-agents-and-overrides)).

**Response `200 OK`:**
```json
[
  {
    "id": "...",
    "versionId": "...",
    "name": "assistant",
    "description": "...",
    "systemPrompt": "...",
    "executionKind": "lari",
    "executionProfileId": null,
    "providerConnectionId": null,
    "chatClientName": "OpenRouter",
    "modelId": "anthropic/claude-3.5-sonnet",
    "temperature": 0.7,
    "topP": null,
    "topK": null,
    "maxOutputTokens": null,
    "reasoningEffort": null,
    "reasoningOutput": null,
    "isEnabled": true,
    "toolNames": ["search_knowledge_base", "search_document"],
    "hooks": [],
    "skillBindings": [],
    "delegationTargetIds": [],
    "parentAgentIds": [],
    "childAgentIds": [],
    "isFirstLevel": true,
    "isDelegationOnly": false,
    "hierarchyRole": "FirstLevel",
    "kind": "Custom",
    "delegationMode": "Explicit",
    "ownerModule": null,
    "autoDelegateToAllAgents": false,
    "knowledgeBases": ["my-collection"],
    "tags": [],
    "risk": "ReadOnly",
    "requiresApproval": false,
    "requiredRoles": [],
    "requiredProfiles": [],
    "ragPolicyId": null,
    "memoryPolicyId": null,
    "tenantId": "default",
    "createdAt": "...",
    "isShared": false,
    "origin": "tenant",
    "hasModuleDefault": false,
    "isCustomized": false,
    "customizedFields": [],
    "hostDefault": {}
  }
]
```

`origin` is `host` for a system-shared agent and `tenant` for an agent owned by the tenant (including module-seeded agents). `isCustomized` is true for a host agent the tenant has customized, and for a module agent that differs from its module default. `customizedFields` lists, in editor order, the fields that differ from what the host (or the module) defines, and `hostDefault` gives the value the host defines for each of them, in the shape of this response (for example `"systemPrompt": "..."`); both are empty when nothing is customized.

`hooks` lists the agent's hooks (`name`, `eventType`, `actionType`, `target`, `isEnabled`, `condition`, `arguments`), including hooks that code defined; see [Hooks on an agent](#hooks-on-an-agent) for the fields. `target` is a tool name or a host command id, never command text.

The topology fields (`parentAgentIds`, `childAgentIds`, `isFirstLevel`, `isDelegationOnly`, `hierarchyRole`) are derived from the tenant's delegation edges; `hierarchyRole` is `RootOrchestrator`, `FirstLevel`, `Intermediate` or `DelegationOnly`. `hasModuleDefault` and `isCustomized` tell the editor whether a module-owned agent can be [reset](#post-apiadminagentsagentidreset). Agents are returned ordered by name.

### `POST /api/admin/agents`

Create a new agent. The agent store must be mutable (`IMutableAgentRegistry`); a read-only registry answers `501`.

**Request body:**
```json
{
  "name": "my-agent",
  "description": "My custom agent",
  "systemPrompt": "You are a helpful assistant.",
  "executionKind": "lari",
  "chatClientName": "OpenRouter",
  "modelId": "anthropic/claude-3.5-sonnet",
  "temperature": 0.7,
  "topP": null,
  "topK": null,
  "maxOutputTokens": null,
  "isEnabled": true,
  "toolNames": ["search_knowledge_base"],
  "knowledgeBases": [],
  "tags": ["production"],
  "delegationTargetNames": ["Researcher"],
  "ragPolicyId": null,
  "memoryPolicyId": null,
  "autoDelegateToAllAgents": false,
  "risk": "ReadOnly",
  "requiresApproval": false,
  "requiredRoles": [],
  "requiredProfiles": [],
  "skillBindings": [ { "skillKey": "core.knowledge-research", "isEnabled": true, "toolOverride": null } ],
  "responseSchema": {
    "name": "classification",
    "schema": { "type": "object", "properties": { "label": { "type": "string" } }, "required": ["label"], "additionalProperties": false },
    "strict": true
  },
  "hooks": [
    {
      "name": "audit",
      "eventType": "RunCompleted",
      "actionType": "ExecuteTool",
      "target": "search_knowledge_base",
      "isEnabled": true,
      "condition": "type == 'RunCompleted'",
      "arguments": { "limit": 5 }
    }
  ]
}
```

- `name` and `description` are required. A `lari` agent needs a `chatClientName` that is a model-provider module enabled for the tenant and a `modelId`. `temperature` must be between 0 and 2, `topP` greater than 0 and at most 1, `topK` and `maxOutputTokens` greater than 0.
- `executionKind` is `lari` (default; a missing value means `lari` on create and keeps the current kind on update), `claude-code`, `codex` or `opencode`. CLI kinds also send `executionProfileId`, `providerConnectionId` and `modelId` chosen from [`GET /api/admin/agent-execution-options`](#get-apiadminagent-execution-options); an unknown kind, a disabled feature or an unresolvable combination is a `400`. See [CLI agents](../runtime/cli-agents.md#api).
- `toolNames`, `knowledgeBases`, `ragPolicyId`, `memoryPolicyId` and each `skillBindings[].skillKey` must exist for the tenant (collections must also be enabled); otherwise `400`.
- `delegationTargetNames` (optional) lists the **names** of other agents in this tenant
  that this agent may delegate to. Each name is resolved to that agent's
  `AgentId` and exposed back as `delegationTargetIds`. An unknown name, or the agent's own
  name (self-delegation), is rejected with `400`. Delegating to a currently-disabled agent
  still resolves at save time — deeper cycle/depth limits are enforced at run time
  (see [Multi-agent delegation](../runtime/execution-loop.md#multi-agent-delegation)), not here.

#### Response schema of an agent

`responseSchema` (optional) makes a `lari` agent answer with JSON that follows a schema; the runtime asks the provider for it and validates the final answer (see [Structured output](../runtime/execution-loop.md#structured-output)). `name` is required (letters, digits, `_` and `-`, at most 64 characters), `schema` is the JSON Schema document as a JSON object of at most 64 KiB, and `strict` defaults to `true`. On create, a missing or `null` value means a free-text agent. On update, `null` or a missing field keeps the stored schema, so a client that does not know the member never drops it; a schema replaces it, and `"clearResponseSchema": true` removes it. A bad name, a missing or non-object `schema`, or a schema on a CLI agent is a `400`. Every agent in the list and create/update responses reports `responseSchema` as `{ name, schema, strict }` or `null`.

#### Reasoning and delegation mode of an agent

Three optional members set how a `lari` agent thinks and how it finds agents to delegate to. All three are additive: a client that does not know them keeps working, and an omitted member never changes what is stored.

| Member | Values | Rules |
| --- | --- | --- |
| `reasoningEffort` | `None`, `Low`, `Medium`, `High`, `ExtraHigh` | Asks the model to think at this effort. `None` asks for no thinking. Names are case-insensitive; a number or any other text is a `400` that lists the allowed values. |
| `reasoningOutput` | `None`, `Summary`, `Full` | How much of the reasoning the provider returns. Same value rules. |
| `delegationMode` | `Explicit`, `AllVisibleAgents`, `FirstLevelAgents` | How the agent finds delegation targets, see below. |

- **Omitted keeps, null clears nothing.** On create a missing `reasoningEffort` or `reasoningOutput` means unset (the agent sends no reasoning request, so cost and behavior do not change). On update a missing or `null` member keeps the stored value; `"clearReasoningEffort": true` and `"clearReasoningOutput": true` remove it (the same pattern as `clearResponseSchema`; when a value and its clear flag are both sent, the clear wins). The agent responses report `reasoningEffort` and `reasoningOutput` as the name or `null`.
- **CLI agents.** An external CLI agent runs its own model loop, so a `reasoningEffort` or `reasoningOutput` on a `claude-code`, `codex` or `opencode` agent is a `400`, and switching an agent to one of those kinds clears the stored values. `delegationMode` applies to every kind.
- **What the provider does with them.** The runtime sets the request's reasoning options only when at least one of the two is set. Anthropic: effort `None` sends `thinking: disabled` (on a model that cannot disable thinking nothing is sent); any other effort or an output setting asks for adaptive thinking; effort maps to `low`, `medium`, `high` or `xhigh` and a level the model does not accept is adjusted to the nearest accepted one; output `None` omits the reasoning from the answer, `Summary` and `Full` both return a summary (the API has no raw reasoning). A manual `ThinkingBudgetTokens` on the module takes precedence, and an agent with no reasoning uses the module's `DefaultEffort` when the model accepts it. OpenRouter applies only an effort other than `None`. AWS Bedrock turns an effort other than `None` into a thinking token budget (1024, 4096, 16384 or 32768 tokens for `Low` to `ExtraHigh`) and ignores the output setting. Google Vertex AI maps the effort to a thinking level and returns thoughts unless the output is `None`. A provider that does not support reasoning ignores both. See [Anthropic](../providers/index.md) for the model rules.
- **Which levels a model takes.** `GET /api/admin/agent-providers` lists, per model, `capabilities`; the Anthropic catalog adds one flag per effort level the model accepts (`effort.low`, `effort.medium`, `effort.high`, `effort.xhigh`, `effort.max`) next to the `thinking.*` flags. No other provider catalog declares levels, so for those the console offers the full list. The agent enum has no `max`; that level is reachable only through the Anthropic module's `DefaultEffort`.
- **Delegation mode.** `Explicit` lets the agent delegate only to `delegationTargetNames`. `AllVisibleAgents` also offers the newest enabled agents of the tenant (up to `Runtime:Limits:MaxAutoDelegationTargets`) in addition to the listed ones. `FirstLevelAgents` replaces the listed ones with the agents no other agent delegates to, and falls back to the listed ones when the host registers no topology resolver. Each target is still checked against the caller's access and the delegation limits when the run starts. A supplied `delegationMode` wins and sets `autoDelegateToAllAgents` to match (`true` only for `AllVisibleAgents`); sending both with a conflicting value is a `400`. A client that sends only the older `autoDelegateToAllAgents` keeps its behavior: `true` selects `AllVisibleAgents`, `false` returns an agent in `AllVisibleAgents` to `Explicit` and leaves any other mode alone. Omitting both keeps the stored mode. Resetting a module agent to its default (`POST /api/admin/agents/{id}/reset`) restores the reasoning members and the delegation mode to the values of the module default. Before this release an update that omitted `delegationMode` and sent `autoDelegateToAllAgents: false` also turned a stored `FirstLevelAgents` into `Explicit`; it no longer does.

#### Provider settings of an agent

`providerOptions` (optional, `lari` agents only) is a map from a provider module parameter name to the value this agent uses instead of the provider's. It applies only to runs of this agent and only to parameters the provider module marks agent-overridable; see [Provider settings per agent](../providers/index.md#provider-settings-per-agent) for the layering and the rules.

- **Omitted keeps, a map replaces, `{}` clears.** On create a missing member means no settings. On update a missing or `null` member keeps the stored map while the provider (`chatClientName`) is unchanged; a map, even an empty one, replaces it. Changing the provider, or switching the agent to a CLI kind, drops the stored map, because the keys were validated against the old provider.
- **Validation (`400`, message names the setting).** A key that is not declared by the provider, is not agent-overridable, is a secret, an endpoint or URL, or read-only is refused; so is a parameter the host pins through configuration. The value is checked with the module's own typed rules (type, range, choices, pattern). A numeric parameter marked as a ceiling cannot exceed a value an operator set (host configuration or a tenant value); the declared default is not a limit. An empty value means "not overridden" and is dropped. Keys match the descriptor's name without regard to case and are stored in its casing; at most 32 settings of at most 512 characters.
- **Response.** Every agent carries `providerOptions` (an empty object when none are set); values are never secret.
- **At run time** the same checks run again. A key that was removed, renamed, pinned or invalidated since the save is ignored and never fails the run; a ceiling value is clamped to the current operator value. The run shows what it used: one `ModelRequestStarted` event ("Provider settings for this agent: Key=Value.") whose data is `{ "reason": "provider_options", "providerOptions": { ... }, "ignored": [ { "option", "reason" } ] }`, the tag `lari.provider.options` (`Key=Value;...`) and one `lari.provider.option.ignored` event per ignored setting on the `AgentRun` span, and a warning log per ignored setting. An agent without options adds none of this. Values are non-secret by construction.

`GET /api/admin/agent-providers/{name}/options` returns `{ "provider", "available", "options": [ { "name", "displayName", "description", "type", "allowedValues", "min", "max", "unit", "optionsSource", "allowCustomValue", "validationPattern", "formatHint", "isCeiling", "limit", "isHostPinned", "providerValue" } ] }`: the settings an agent may override for that provider, with the same control metadata as `GET /api/admin/modules/{name}/parameters`, plus `providerValue`, the provider's effective value for the tenant (host configuration over tenant configuration over the declared default; `null` when unset) and, for a ceiling setting, `limit`, the value an operator set that the agent cannot exceed (`null` when none is set). Secrets, endpoints and read-only parameters are never listed. A provider the host does not wire answers `200` with `available: false` and no options. A field with `optionsSource: "model-catalog"` takes its choices from `GET /api/admin/modules/{name}/model-options`. Needs `lari.agents.manage`, like the agent endpoints.

#### Hooks on an agent

`hooks` (optional, appended last) sets the agent's [hooks](../runtime/hooks-and-placeholders.md#hooks-and-automation). On create, a missing or `null` value means no hooks. On update, `null` or a missing field keeps the stored hooks (including hooks that code defined), an empty list clears them, and a non-empty list replaces them, so a client sends back what it read. `eventType` and `actionType` are bound by name; a number (also as a string such as `"5"`) or an unknown name is a `400` whose message names the field. The agent field `risk` is bound the same way (`ReadOnly`, `Write`, `Destructive`, `Privileged`).

| Field | Rules |
| --- | --- |
| `name` | Required, trimmed, at most 100 characters, unique per agent ignoring case. |
| `eventType` | Any run event type except `OutputDeltaProduced` and `ReasoningDeltaProduced`, which the runtime publishes once per streamed chunk and which stay code-only. |
| `actionType` | `ExecuteTool` (default), `BashCommand` or `Script`. |
| `target` | `ExecuteTool`: the name of a tool visible to the tenant. A tool that needs approval (`requiresApproval`, or risk `Destructive` or `Privileged`) is rejected because the runtime would refuse it on every event. `BashCommand` and `Script`: the id of a command registered on the host (see [`GET /api/admin/hook-commands`](#get-apiadminhook-commands)). Shell text is never accepted or stored. |
| `isEnabled` | Default `true`. |
| `condition` | Optional, at most 512 characters, parsed with the [hook condition grammar](../runtime/hooks-and-placeholders.md#hook-conditions); an unparsable condition is a `400` that returns the parse error, so a condition that would never filter is never stored. |
| `arguments` | `ExecuteTool` only: a JSON object of at most 8 KiB with at most 5 container levels (the top-level object is the first). Stored as plain values (`string`, integer, double, `bool`, `null`, nested objects and arrays). They are not checked against the tool's schema at save time; a mismatch fails when the hook runs and is logged. `BashCommand` and `Script` take no arguments: a non-empty object is a `400`. |

At most 10 hooks per agent. Hooks run with the run's tenant and caller rights through the same tool pipeline as a model tool call; a hook that fails is logged and skipped, and the run continues.

Command hooks (`BashCommand`, `Script`) run operator-owned shell text with the host process's rights, so they are opt-in twice: the host registers a `HookCommandAllowlist` (command id to command text, set in code) and lists the tenant in `Runtime:Hooks:CommandHookTenants` (default empty). A request that carries a command hook for a tenant that is not listed is `403`; an id that is not registered, or a host without an allowlist, is `400`. The message does not reveal other ids.

**Response `201 Created`:** Agent details (same shape as the list items)

**Errors:**
- `400` — validation failure, including an unresolvable `delegationTargetNames` entry
  (unknown agent name in this tenant) and any hook rule above
- `403` — `hooks` contains a command hook and the tenant is not in `Runtime:Hooks:CommandHookTenants`
- `501` — the host's agent registry is read-only

### `PUT /api/admin/agents/{agentId}`

Update an existing agent. Creates a new `VersionId`.

**Request body:** Same as create. Note that `delegationTargetNames` containing the agent's
own (possibly just-renamed) name is rejected with `400` — an agent cannot delegate to itself. `hooks` follows the [update rules](#hooks-on-an-agent): omitted keeps, `[]` clears, a list replaces. The `403` for a command hook applies here too.

**Response `200 OK`:** Updated agent details. `404` for an agent another tenant owns or that does not exist, `501` for a read-only registry. For a `lari` agent the CLI fields are cleared; for a CLI agent `chatClientName` is cleared.

**A host-defined agent** (`origin: "host"`, a system-shared agent such as the DefaultAgent) is editable through this route too. The edit never rewrites the shared definition: the fields that now differ from the host definition are saved as this tenant's **override**, and the response is the effective agent (`isCustomized`, `customizedFields`, `hostDefault` describe it). A save that leaves nothing different removes the override. Rules: the `name` must stay the host's (`400` otherwise); `delegationMode`, the kind and the identity are the host's; `isEnabled` can be overridden, which is how a host agent is disabled; the DefaultAgent may keep an empty `chatClientName` and `modelId` (automatic provider), any other agent needs a provider and a model; a security-relevant field (`requiredRoles`, `requiredProfiles`, `requiresApproval`, `risk`) is overridable like on a tenant agent, because the editing administrator already administers the tenant. The audit log records `AgentOverrideSet` with the changed fields. See [Host-defined agents](#host-defined-agents-and-overrides).

### `POST /api/admin/agents/{agentId}/reset`

Reset a module-owned agent to the library default its module registered (`ModuleAgentCustomizationService`). Only agents with a module default can be reset.

**Response `200 OK`:** the reset agent (list-item shape). `404` when the agent is not in the tenant, `409` (`This agent is not owned by a module with a registered library default.`) when it has no module default, `501` for a read-only registry.

### `DELETE /api/admin/agents/{agentId}/override`

Reset to default: erases this tenant's customization of an agent and returns it to what its owner defines. `lari.agents.manage`, tenant-scoped.

- A host-defined agent: removes the tenant's override. **`204 No Content`**, audited as `AgentOverrideReset`. `404` (`This agent is not customized.`) when there was no override (so a second call is `404`), and `404` for an unknown agent or one that another tenant owns.
- A module-owned agent that differs from its module default: restores the module default, like [`POST .../reset`](#post-apiadminagentsagentidreset). `204`; `404` when it already matches.
- An agent created in the tenant has nothing to reset: `409`.

Runs already in progress keep the definition they started with; a run that was waiting for an approval resumes on the current definition.

### Host-defined agents and overrides

An agent the host defines (system-shared, `origin: "host"`) stays the host's source of defaults. A tenant's edits are a field-level patch stored per tenant (`origin` and `isCustomized` in the list tell which agents are customized): only the changed fields are stored, so a later host change to a field nobody customized still reaches every tenant. The customizable fields are `description`, `systemPrompt`, `executionKind`, `executionProfileId`, `providerConnectionId`, `chatClientName`, `modelId`, `temperature`, `topP`, `topK`, `maxOutputTokens`, `responseSchema`, `isEnabled`, `reasoningEffort`, `reasoningOutput`, `providerOptions`, `hooks`, `toolNames`, `skillBindings`, `delegationTargetIds`, `knowledgeBases`, `tags`, `ragPolicyId`, `memoryPolicyId`, `risk`, `requiresApproval`, `requiredRoles` and `requiredProfiles`. The runtime reads the effective agent (host definition plus the tenant's override) on the next run; nothing is cached. See [Agents and runs](../core/agents-and-runs.md#host-defined-agents-and-tenant-overrides).

### `DELETE /api/admin/agents/{agentId}`

Delete an agent.

**Response `204 No Content`** or `404 Not Found` (`501` for a read-only registry). A host-defined agent cannot be deleted: **`409`** (`A host-defined agent cannot be deleted. Disable it instead.`); disable it with `PUT` (`isEnabled: false`) and reset the override to enable it again.

### `GET /api/admin/hook-commands`

Tells the agent editor whether command hooks can be authored for the caller's tenant and which command ids exist. `lari.agents.manage`, tenant-scoped.

**Response `200 OK`:**
```json
{ "allowed": true, "commands": [ { "id": "audit-log" } ] }
```

`allowed` is `true` only when the host registered a `HookCommandAllowlist` and the tenant is listed in `Runtime:Hooks:CommandHookTenants`; otherwise it is `false` and `commands` is empty. Only ids are returned, never command text, environment or working directory.

### `GET /api/admin/agent-execution-options`

List the CLI execution profiles and connections enabled for the tenant, so the agent editor can offer an explicit choice. Credentials, executables and endpoints are never returned; the list is empty when CLI agents are disabled (`CliExecutionCatalog` is not registered).

**Response `200 OK`:**
```json
[
  {
    "executionKind": "claude-code",
    "profileId": "claude-default",
    "revision": "1",
    "connections": [
      { "id": "anthropic-main", "provider": "anthropic", "revision": "1", "models": [ { "id": "claude-sonnet-5-5", "name": "claude-sonnet-5-5" } ] }
    ]
  }
]
```

### `GET /api/admin/agent-providers`

List registered chat client providers and their available models.

**Response `200 OK`:**
```json
[
  {
    "name": "OpenRouter",
    "error": null,
    "models": [
      {
        "id": "anthropic/claude-3.5-sonnet",
        "name": "Claude 3.5 Sonnet",
        "description": "...",
        "contextLength": 200000,
        "supportedParameters": ["temperature", "topP", ...],
        "lifecycle": null,
        "deprecatedAt": null,
        "retiresAt": null,
        "capabilities": null
      }
    ]
  }
]
```

`error` is `null` when the model catalog was read, otherwise `{ "category": "Unauthorized", "requestId": "req_..." }` (the `LariErrorCategory` name; `requestId` only when the provider adapter kept one; never a provider message). The provider still returns its configured default model in that case. `lifecycle`, `deprecatedAt`, `retiresAt` and `capabilities` (a map of boolean flags such as `thinking.adaptive`) are filled by providers that report them, today Anthropic.

**Query parameters (both optional):**
| Parameter | Description |
| --- | --- |
| `executionKind` | `lari`, `claude-code`, `codex` or `opencode` (trimmed, case-insensitive). Absent or blank: the legacy response above, unchanged and without a version header. Any other value, or a repeated parameter, is `400` "Unknown agent execution type." |
| `executionProfileId` | Only valid together with a CLI `executionKind` (otherwise `400` "executionProfileId requires a CLI executionKind."). Compared ordinally. A profile that does not exist for the caller's tenant, is disabled, or has another kind returns `200` and `[]`. |

A call that carries `executionKind` answers with the header `X-Lari-Catalog-Version: 2`. `executionKind=lari` returns the legacy array above. A CLI kind returns one entry per enabled connection of each enabled profile of that kind for the caller's tenant (the models are the configured ones; no provider module or remote model list is called):

```json
[
  {
    "name": "openai-main",
    "connectionId": "openai-main",
    "executionKind": "codex",
    "executionProfileId": "codex-default",
    "provider": "openai",
    "revision": "rev-1",
    "models": [ { "id": "gpt-5", "name": "gpt-5" } ]
  }
]
```

`name` repeats the connection id. Disabled profiles and connections are omitted; credentials, executables, endpoints and base URLs are never returned. The result is `[]` when CLI agents are not enabled on the host. Capabilities and an "unavailable reason" per connection are not modeled (`CliProviderConnection` has neither). `GET /api/admin/agent-execution-options` is unchanged.

### `GET /api/admin/tools`

List all tools available to the tenant (local, API, MCP).

**Response `200 OK`:**
```json
[
  {
    "name": "search_knowledge_base",
    "displayName": "search_knowledge_base",
    "source": "Local",
    "description": "...",
    "risk": "ReadOnly",
    "requiresApproval": false,
    "requiredRoles": [],
    "requiredPermissions": []
  }
]
```

### `GET /api/admin/budgets`

List all budgets for the tenant.

**Response `200 OK`:** `LariBudget[]`

### `POST /api/admin/budgets`

Create a budget.

**Request body:**
```json
{
  "userId": null,
  "agentId": null,
  "limitType": "Currency",
  "limit": 50.00,
  "period": "Monthly",
  "alertThreshold": 0.8,
  "isActive": true,
  "currency": "USD",
  "maxTokensPerConversation": null,
  "maxTokensPerEmbedding": null,
  "maxTokensTotal": null
}
```

- `userId` and `agentId` scope the budget to one user of the tenant and/or one agent of the tenant; both `null` is a tenant-wide budget. An unknown user or agent is a `400`.
- `limit` must be greater than zero, except for a token budget that sets `maxTokensPerConversation` or `maxTokensPerEmbedding`: there `limit` may be `0`, which means no aggregate cap for the period (only the per-conversation and per-embedding limits apply). `alertThreshold` greater than 0 and at most 1. A `Currency` budget needs a `currency`.
- A `Tokens` budget needs at least one of `maxTokensPerConversation`, `maxTokensPerEmbedding` and `maxTokensTotal` (all positive when set); `maxTokensTotal` overrides `limit` as the cap. See [Billing and pricing](../core/billing-and-pricing.md#budgets).

**Response `201 Created`:** `LariBudget`

### `PUT /api/admin/budgets/{budgetId}`

Update a budget.

**Request body:** Same as create

**Response `200 OK`:** Updated `LariBudget`. `404` when the budget is not in the tenant, `400` for the validation errors above.

### `DELETE /api/admin/budgets/{budgetId}`

Delete a budget.

**Response `204 No Content`** or `404 Not Found`

### `GET /api/admin/budgets/progress`

Spend against every active budget of the tenant, from `IBudgetProgressService`.

**Response `200 OK`:** `BudgetProgressReport`
```json
{
  "generatedAtUtc": "2026-11-23T10:00:00Z",
  "budgets": [
    {
      "budgetId": "...",
      "scope": "Tenant",
      "scopeTarget": null,
      "userId": null,
      "agentId": null,
      "limitType": "Currency",
      "limit": 50,
      "currentSpend": 12.5,
      "remaining": 37.5,
      "usagePercentage": 0.25,
      "period": "Monthly",
      "periodLabel": "...",
      "isBreached": false,
      "isApproaching": false,
      "currency": "USD",
      "estimatedNextCallTokens": null,
      "largestAgentEstimateTokens": null,
      "agentsInScope": 0,
      "agentsBlockedCount": 0,
      "estimatedNextCallUsd": null,
      "heldTokens": 0,
      "wouldBlockNextCall": false,
      "blockingReason": null
    }
  ],
  "tenantBudgets": [ "... same items with scope Tenant ..." ],
  "userBudgets": [ "... same items with scope User ..." ],
  "agentBudgets": [ "... same items with scope Agent ..." ]
}
```

`scope` is `Tenant`, `User` or `Agent` (a budget with a user and an agent reports `User` and keeps its `agentId`); `scopeTarget` is the user id or agent id (null for a tenant budget). For token budgets, `wouldBlockNextCall` is true when the next model call would be refused before it is sent: the budget is used up, or even the smallest estimated call in the budget's scope (`estimatedNextCallTokens`) is larger than the remaining tokens less `heldTokens`. The estimate is computed from the definitions of the agents in scope (system prompt, tool schemas, a configured typical history and user turn, the output cap), never from a call a process observed, so it is the same on every replica and after a restart; `largestAgentEstimateTokens`, `agentsInScope` and `agentsBlockedCount` say how many agents it concerns ("3 of 12 agents are blocked"), and a currency budget carries `estimatedNextCallUsd` when the model has a price. `heldTokens` counts the holds of every replica. `blockingReason` then reads, for example, `Next call blocked: even the smallest agent in scope needs an estimated 1,200 tokens > remaining 200 (used 800, held 0, limit 1000)`. A budget can block while it is not yet breached; an exceeded budget always blocks (`Budget used up: ...`).

`scope` is `User` when the budget has a `userId` and `Tenant` otherwise (an agent-scoped budget without a user is reported as `Tenant`).

---

## Admin — Access profiles (`/api/admin/access-profiles`)

Access profiles are named sets of permissions. A user holds up to 10 and the effective access is the **union** (there is no deny). The four built-in profiles (`administrator`, `developer`, `operator`, `viewer`) live in code, are read-only and have `version: 0`; custom profiles are per tenant, with ids `apf_` plus 26 characters. Every route needs `lari.profiles.manage`. Errors come as `{ "message", "code", ...details }`.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/permissions` | The permission catalogue (see below) |
| `GET` | `/api/admin/access-profiles` | Built-in and custom profiles with `userCount`, plus `limits` |
| `GET` | `/api/admin/access-profiles/{id}` | One profile (`404 profile_not_found`) |
| `POST` | `/api/admin/access-profiles` | Create a custom profile |
| `PUT` | `/api/admin/access-profiles/{id}` | Replace a custom profile (optimistic concurrency) |
| `DELETE` | `/api/admin/access-profiles/{id}` | Delete a custom profile that nothing references |
| `POST` | `/api/admin/access-profiles/{id}/clone` | Copy any profile (built-in included) into a new custom one |
| `GET` | `/api/admin/access-profiles/{id}/usage` | Who and what references the profile |

**Profile:** `{ "id", "name", "description", "builtIn", "permissions": ["lari.audit.read", ...], "version", "userCount" }` plus `createdAt`, `createdBy`, `updatedAt`, `updatedBy` on a custom profile. `userCount` is omitted from create and update answers.

`GET /api/admin/access-profiles` answers `{ "items": [Profile], "limits": { "maxProfiles": 100, "maxPerUser": 10 } }`.

### `POST /api/admin/access-profiles`

**Request body** (closed: an unknown member is a `400`): `{ "name": "Run auditor", "description": "...", "permissions": ["lari.audit.read", "lari.runs.manage_all"] }`. The name is trimmed and NFKC-normalized, 2-60 characters without control characters, unique per tenant ignoring case and width, and not a built-in name. The description has at most 280 characters and 4 lines. Permissions are de-duplicated and sorted (at most 200); a custom profile may hold only tenant-level ids of the catalogue (core or declared by a tool), never a host-level one.

**Response `201 Created`:** the profile. **Errors:** `400 invalid_name`, `400 reserved_name`, `400 invalid_description`, `400 too_many_permissions`, `400 host_level_permission`, `400 unknown_permission`, `409 name_taken`, `409 profile_limit_reached`, `403 grant_not_allowed` (body `permission` and `reason`: a caller can only put permissions they hold in a profile; an Administrator may also grant tool-defined ids unless they are grant-restricted, in which case `reason` is `"restricted_grant"`).

### `PUT /api/admin/access-profiles/{id}`

**Request body** (closed): the whole definition plus the `version` the client read: `{ "name", "description", "permissions", "version" }`. **Response `200 OK`:** the profile with the new `version`. The change applies to every holder on their next request. **Errors:** as create, plus `400 version_required`, `409 version_conflict` (body `current`: the stored profile), `409 builtin_read_only`, `404 profile_not_found`, and `403 profile_more_powerful` when the profile as stored holds permissions the caller does not, a grant-restricted one included (the caller cannot edit it; body `permission`, `reason`). Taking a permission away is always allowed.

### `DELETE /api/admin/access-profiles/{id}`

**Response `204`.** `409 profile_in_use` (body `users`, `agents`, `registrationDefault`) while a user holds it, an agent requires it or it is a registration default; `409 builtin_read_only`; `403 profile_more_powerful`; `404 profile_not_found`.

### `POST /api/admin/access-profiles/{id}/clone`

**Request body** (optional, closed): `{ "name": "Copy of Viewer" }`; without a name the copy is named after the source. The copy keeps only the permissions the caller holds (a grant-restricted permission the caller lacks is left out, even for an Administrator). **Response `201 Created`:** the profile plus `droppedPermissions` (the ones left out). **Errors:** `400 invalid_name`, `400 reserved_name`, `409 name_taken`, `409 profile_limit_reached`, `404 profile_not_found`.

### `GET /api/admin/access-profiles/{id}/usage`

**Response `200 OK`:** `{ "users": [ { "userId", "displayName", "email", "isActive" } ], "userCount", "agents": [ { "id", "name" } ], "agentCount", "registrationDefault" }`. The lists hold the first 50; the counts are the totals.

### `GET /api/admin/permissions`

The catalogue the console builds profiles from. The answer depends on the caller and is sent with `Cache-Control: no-store`.

```json
{
  "areas": [
    { "id": "runs", "label": "Runs", "order": 10,
      "permissions": [
        { "id": "lari.runs.execute", "label": "...", "description": "...", "source": "core", "hostLevel": false, "governance": false, "grantable": true, "restrictedGrant": false, "grantReason": null, "declaredBy": [] }
      ] }
  ],
  "hostLevel": [ { "id": "lari.tenants.manage", "label": "...", "description": "...", "source": "core", "hostLevel": true, "grantable": false, "restrictedGrant": false, "grantReason": "host_level", "declaredBy": [] } ]
}
```

`governance` is true for the permissions that read or change what other people do or the tenant itself; a profile that holds one cannot be a registration default. `grantable` tells whether the caller may put the permission in a profile (they hold it, or are an Administrator and it is tool-defined and not grant-restricted). `restrictedGrant` is `true` when a module declared the permission grant-restricted: only a caller that holds it can grant it, an Administrator included. `grantReason` says why a permission is not grantable: `"restricted_grant"` (restricted and not held), `"not_held"` (any other permission the caller lacks), `"host_level"` (the two host-level permissions) or `null` when it is grantable; the console shows it next to the disabled checkbox. Tool-defined permissions appear with `source: "tool"` and `declaredBy` listing the tools. `hostLevel` lists the two permissions kept on the membership (`lari.tenants.manage`, `lari.platform.view`); they are never `grantable` here.

### The `403 permission_required` body

Every route guarded by a permission answers `403` with `{ "message": "This action requires the permission '<id>'.", "code": "permission_required", "permission": "<id>" }` when the caller lacks it.

### Audit

The security audit records `AccessProfileCreated` (also for a clone), `AccessProfileUpdated`, `AccessProfileDeleted`, `UserAccessChanged` and `AccessGrantRefused` (a grant refused by the escalation rules).

---

## Admin — RAG (`/api/admin/rag`)

### Search policy templates

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` / `POST` | `/api/admin/rag/policies` | List or create tenant RAG policy templates. |
| `GET` / `PUT` / `DELETE` | `/api/admin/rag/policies/{policyId}` | Read, update, or delete one tenant template. |

These routes require `lari.knowledge.manage`. A create request accepts a
policy name, optional description, hybrid-search settings, optional chunking
settings, and a query-log toggle:

```json
{
  "name": "balanced-search",
  "description": "Default retrieval settings",
  "hybridSearch": {
    "vectorEnabled": true,
    "keywordEnabled": true,
    "graphEnabled": false,
    "fusionType": "ReciprocalRankFusion",
    "maxResults": 5
  },
  "chunking": {
    "strategy": "MarkdownAware",
    "maxTokensPerChunk": 500,
    "overlapTokens": 0,
    "semanticBreakpointPercentile": 0.85
  },
  "queryLogEnabled": true
}
```

Names are required, limited to 120 characters, and unique case-insensitively
within the tenant (a duplicate name on create or update is a `409`). Supplied `hybridSearch` requires `maxResults` between 1 and 20 (`400` "Hybrid search MaxResults must be between 1 and 20."; a larger value stored earlier is clamped at search time),
`rrfK > 0`, a finite `minScore` when one is sent (`null` or absent means no relevance floor, see [RAG](../rag/index.md#relevance-floor)), non-negative weights and at least one enabled source (`vectorEnabled`,
`keywordEnabled` or `graphEnabled`; otherwise `400` "Enable at least one search
source."). A `ChatModel` reranker's `rerankModelId` must be the name of a registered chat client (`400` listing the registered names; empty means the host default, and the field is ignored for the `Heuristic` reranker). Collection create and update apply the same rule to their hybrid-search
settings; configurations stored earlier with every source off are not rewritten and
keep returning empty results. Supplied `chunking` is validated by the same rule as ingestion
(`ChunkingOptions.Validate()`): `maxTokensPerChunk >= 1`, `overlapTokens` from 0 up to but not including
`maxTokensPerChunk`, and `semanticBreakpointPercentile` from 0 through 1 (`400` otherwise). On update,
omitted hybrid-search, chunking, and query-log values keep their current value.
`chunking: null` also keeps the current value; send `"clearChunking": true` to remove the stored chunking
(`chunking` together with `clearChunking: true` is a `400`). Chunking is an ingestion default selected with the
`policyId` form field of the upload, preview and import routes (see [Documents](#documents));
it does not bind to collections or agents.

An agent is bound by setting `ragPolicyId` in its create/update payload; the
admin API verifies that the policy belongs to the same tenant. See the
[RAG guide](../rag/index.md#effective-search-configuration-and-agent-policies)
for the portions of the policy that current agent-driven search and indexing
actually consume.

### Collections

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/rag/collections` | List collections |
| `POST` | `/api/admin/rag/collections` | Create collection |
| `PUT` | `/api/admin/rag/collections/{id}` | Update collection |
| `DELETE` | `/api/admin/rag/collections/{id}` | Delete collection |

**Create/Update request body:**
```json
{
  "name": "my-knowledge",
  "description": "Project documentation",
  "embeddingDimensions": 1536,
  "isEnabled": true,
  "hybridSearch": null,
  "queryLogEnabled": null,
  "embeddingModuleName": null,
  "embeddingModel": null
}
```

`hybridSearch` (see the policy body above), `queryLogEnabled`, `embeddingModuleName` and `embeddingModel` are optional. Create returns `201` with the collection, update `200`, and an unknown collection `404`; `400` carries the validation message of `IRagManagementService`.

**Update errors:** `400` for an invalid request or a changed `embeddingDimensions`. `409` with `{ "code": "rag_embedding_change_refused", "message": "..." }` when `embeddingModuleName` or `embeddingModel` changes on a collection that already has documents (old chunks keep vectors from the old model); delete the documents or create a new collection and re-index. Changing them on an empty collection succeeds.

### Documents

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/rag/collections/{id}/documents` | List documents in collection |
| `POST` | `/api/admin/rag/collections/{id}/documents` | Add text document |
| `POST` | `/api/admin/rag/collections/{id}/documents/upload` | Upload file (max 25 MiB). `402` with a `budget_exceeded` problem when a per-embedding token budget refuses the ingestion (the document is stored `Failed`); the same answer for add text and retry |
| `POST` | `/api/admin/rag/collections/{id}/documents/preview` | Extract and chunk a file without indexing it (max 25 MiB; `lari-fileupload` policy) |
| `POST` | `/api/admin/rag/previews/{previewId}/description` | Suggest a collection description from a preview (`lari-rag-description` policy) |
| `POST` | `/api/admin/rag/collections/{id}/import` | Import a batch of files (max 300 MiB) |
| `GET` / `PUT` | `/api/admin/rag/import-settings` | Read or replace the tenant's import limits |
| `PUT` | `/api/admin/rag/documents/{id}` | Update document metadata |
| `POST` | `/api/admin/rag/documents/{id}/retry` | Index a `Failed` document again |
| `POST` | `/api/admin/rag/documents/{id}/rebuild-graph` | Re-extract only the knowledge graph of a `Ready` document from its indexed chunks (no embedding) |
| `GET` | `/api/admin/rag/collections/{id}/graph` | Graph tab: the collection's summary and one page of its documents joined with the graph counts (see below) |
| `GET` | `/api/admin/rag/documents/{id}/graph` | Graph tab: a page of the document's chunks and its top entities |
| `GET` | `/api/admin/rag/documents/{id}/chunks/{index}` | Graph tab: one chunk with its embedding record, entities and neighbours |
| `DELETE` | `/api/admin/rag/documents/{id}` | Delete document |

All ids are GUIDs and are checked against the caller's tenant (`404` otherwise).

**Rebuild graph:** `POST /api/admin/rag/documents/{documentId}/rebuild-graph` (no body, `lari.knowledge.manage`, like retry) re-extracts only the knowledge graph of a `Ready` document, typically one with `warning: "graph_incomplete"`, from the chunks that are already indexed: no embedding call, the vectors and the keyword index are not touched, and the document stays `Ready` and searchable while it runs. `202 Accepted` with the document and `graphRebuildRunning: true`; the work continues in the background and the list shows `warning: null` and `graphRebuildRunning: false` when it ends (poll the document list; a failed rebuild leaves `graph_incomplete` set and logs the cause). `404` for an unknown document or another tenant's; `409` with `{ "code", "message" }` when the document is not `Ready` (`rag_document_not_ready`), the tenant has no graph store or entity extraction is off (`rag_graph_store_unavailable`), or a rebuild of the document is already running (`rag_graph_rebuild_running`). The entity-extraction tokens are billed as `EntityExtraction` usage to the requesting user and the collection and respect the budgets (a spent budget ends the rebuild with the warning still set). See [Rebuilding the graph of one document](../rag/index.md#rebuilding-the-graph-of-one-document).

**Inspect a collection, a document or a chunk (Graph tab).** Three read-only routes (`lari.knowledge.manage`, the caller's tenant) answer what the Graph tab of the RAG screen shows. The catalog gives the vector point id of every chunk (`ChunkIds[i]`), one batch read of the vector store gives the chunk text, section path and location, and the graph (when the tenant's graph store can explore, see [Admin — Graph](#admin--graph-apiadmingraph)) adds entity counts, entities and related chunks. The vector point id and the graph chunk id (`{documentId}-{index}`) differ and are joined by the document id and the chunk index. Without a graph store the routes still answer `200` with `graphAvailable: false` (no entities, no summary): the chunk data does not need the graph. A missing collection or document, one of another tenant, and a chunk index outside the document's chunks (a document that is not indexed has none) answer `404`; the explorer's own routes keep their `501`.

- `GET /api/admin/rag/collections/{id}/graph?offset=0&limit=25` returns `{ "collection": { "id", "name", "vectorStoreName", "embeddingDimensions", "embeddingModuleName", "embeddingModel" }, "graphAvailable", "extractionEnabled", "summary": { "documents", "chunks", "entities", "relationships" } | null, "documents": { "total", "offset", "limit", "items": [{ "id", "title", "status", "chunkCount", "entityCount", "graphIndexed" }] } }`. The document list is the catalog's (ordered by document id, which is creation order for the version-7 ids the ingestion creates) joined with the graph's counts: `entityCount` is `0` and `graphIndexed` `false` for a document the graph has no entry for. `extractionEnabled` is true when an entity extractor is registered on the host (a boolean any administrator may read; the `host` section of the status endpoint is withheld from a tenant administrator).
- `GET /api/admin/rag/documents/{id}/graph?chunkOffset=0&chunkLimit=50&entityLimit=25` returns `{ "document": { "id", "title", "collectionId", "status", "indexed", "chunkCount" }, "graphAvailable", "graphIndexed", "chunks": { "total", "offset", "limit", "items": [{ "index", "graphChunkId", "vectorPointId", "found", "sectionPath", "excerpt", "entityCount" }] }, "entities": [{ "id", "name", "type", "normalizedName", "mentions" }] }`. `indexed` is false when the record has no chunk ids (a failed ingestion resets them); `found` is false when the vector store holds no point for the id; `graphIndexed` is false when the graph has no entry for the document (graph indexing failed).
- `GET /api/admin/rag/documents/{id}/chunks/{index}?neighborLimit=10&includeVector=false` returns `{ "index", "graphAvailable", "text", "sectionPath", "pageStart", "pageEnd", "charStart", "charEnd", "embedding": { "vectorStoreName", "pointId", "dimensions", "distance", "embeddingModuleName", "embeddingModel", "payloadKeys", "found", "vector" }, "entities", "previous": { "index", "excerpt" }, "next", "related": [{ "index", "documentId", "excerpt", "sharedEntities" }] }`. The text comes from the vector payload (the embedded text), or from the graph chunk when the point is missing. `vector` is `null` unless `includeVector=true` and the collection has at most 4,096 dimensions; the vector is never logged. `previous` and `next` come from the catalog ids and the vector store, not from the graph.
- Limits (`400` outside): `limit` and `chunkLimit` 1 to 100, `offset` and `chunkOffset` 0 to 100,000, `entityLimit` 1 to 50, `neighborLimit` 1 to 25.

**Document statuses.** `Processing` (being indexed, or waiting for the ingestion recovery worker after a crash or a failed attempt that will be retried; it is not searchable yet), `Ready` (with `warning: "graph_incomplete"` when entity extraction or the graph write failed: the document is searchable by vector and keyword, but the knowledge graph is incomplete for it; `warning` is `null` otherwise, see [RAG configuration](../rag/index.md)), `Failed` (`error` carries the last error) and `Deleting` (a delete is pending and invisible to search). A worker retries a failing document up to `Rag:Ingestion:MaxAttempts` times with a back-off before it becomes `Failed`; see [RAG ingestion recovery](../rag/index.md#ingestion-recovery).

**Retry:** `POST /api/admin/rag/documents/{documentId}/retry` (no body) puts a `Failed` document back to `Processing` (attempts reset, error cleared) so that the recovery worker indexes it again from its stored content. `202 Accepted` with the document; `409` with `{ "code": "rag_document_not_failed", "message": "..." }` when the document is not `Failed`; `404` for an unknown document or another tenant's; `400` when the catalog does not support ingestion claims (nothing could pick the document up).

**Text document request body:**
```json
{
  "title": "API Guide",
  "description": "REST API documentation",
  "tags": ["api", "rest", "reference"],
  "importance": 4,
  "fileName": "api-guide.txt",
  "contentType": "text/plain",
  "content": "Full document text..."
}
```

The same duplicate check applies to this route (`409` `rag_document_duplicate`, `?replace=true` to update the existing document). `tags` is a JSON array of strings. `fileName` and `contentType` are optional and default to `<title>.txt` and `text/plain`. The document is chunked and embedded with the collection's embedding settings, and listing a collection returns each document with `status`, `chunkCount`, `chunksDone`, `chunksTotal`, `attempt`, `error`, `warning`, `fileName`, `contentType`, `fileSizeBytes` and `lineCount` (`chunksDone` / `chunksTotal` show the progress of a `Processing` document; `chunksTotal` is 0 until it has been chunked). **Background ingestion:** when the host sets `Rag:Ingestion:Background` to `true`, the text-document request above, the file upload and the batch import only queue the documents and answer `202 Accepted` (below); with the switch off (default) they answer as described and nothing changes for existing clients.

An unknown collection (or another tenant's) is `404` on the text-document, file-upload, preview, batch-import and search routes alike (`{ "message": "Collection not found..." }`), never `400`; `400` stays for invalid input and a disabled collection.

The update route `PUT /api/admin/rag/documents/{id}` takes the same body; an omitted `content` keeps the stored content, and `404` is returned for an unknown document.

**File upload:** `multipart/form-data` with fields `file`, `title`, `description`, `tags` (comma-separated), `importance` (default 3), and optionally `previewId` (index the extraction of an earlier preview), `policyId` (a RAG policy whose chunking is the default), `strategy` (`ChunkingStrategyKind`), `maxTokensPerChunk`, `overlapTokens` and `semanticBreakpointPercentile`. For each chunking field the explicit form field wins, then the policy's `chunking`, then the default (500 tokens and overlap 50 for an upload without `previewId`, policy or explicit field; the preview defaults below when `previewId` is sent). Explicit chunking fields are now also honoured without `previewId`. `201` with the document, or `409` with the code `rag_document_duplicate` when the collection already holds the same content (see [Duplicate content](#duplicate-content-is-one-document)); `400` when no file is selected or the resolved chunking is invalid; `404` with `{ "code": "rag_policy_not_found" }` for an unknown or other-tenant `policyId`; `404` and `409` (`PreviewExpired`, `PreviewMismatch`) for a missing, expired or mismatched `previewId`.

#### Duplicate content is one document

A collection holds one document per content, for every way a document gets in: the text-document route, the file-upload route and the batch import. The check lives in `IRagManagementService.AddDocumentAsync`: it hashes the content (SHA-256, line endings normalized, `contentHash` on the document) and compares it with the documents of the same collection. The durable catalogs (MongoDB, PostgreSQL) and the in-memory catalog also enforce a unique index on `(collectionId, contentHash)`, so two requests of the same content that run at the same moment cannot both succeed.

- Same content, no `replace`: nothing is indexed and nothing is embedded. The answer is **`409 Conflict`** with `{ "code": "rag_document_duplicate", "message": "The collection already holds a document with the same content: 'Refund policy' (3f2c...).", "existingDocumentId", "existingTitle", "existingStatus", "collectionId", "contentHash" }`. The existing document keeps its title, tags and chunks.
- `?replace=true` (query parameter of both routes): the existing document is **updated in place**: it keeps its id, takes the new title, description, tags, importance, file name and (for an upload) the chunking of this request, and is indexed again. The answer is `200` with the document and `"replaced": true`. A document that is being deleted (`Deleting`) cannot be replaced: the answer is the `409` above, and the upload can be repeated when the delete has finished.
- `PUT /api/admin/rag/documents/{id}`: a content change to the content of another document of the collection answers the same `409` (naming that other document). Updating a document to its own content is not a duplicate.
- A `Failed` document (no chunks to keep) does not block its content: it is deleted and the new upload is indexed. The check compares content, not file names: the same text under another name is a duplicate, a changed file is not.
- Batch import (`/import`): a file whose content the collection already holds is reported in its own result with `"succeeded": false`, `"code": "rag_document_duplicate"`, `"existingDocumentId"` and the message above; the other files of the batch are imported.
- Only rows that carry a `contentHash` take part: a row stored before the hash existed is not matched. A MongoDB collection that already holds two documents with the same hash must have one removed before the unique index can be created.

The admin RAG screen reads the `409` and shows "Already in this collection" with the message; confirming **Replace** repeats the request with `replace=true`.

**Preview:** `multipart/form-data` with `file`, the optional `policyId` (same precedence and `404` as the upload; the later upload must send the same `policyId` or equivalent options, otherwise `409` `PreviewMismatch`) and the chunking fields `strategy` (default `MarkdownAware`), `maxTokensPerChunk` (default 500), `overlapTokens` (default 0) and `semanticBreakpointPercentile` (default 0.85). Nothing is stored in the collection. `200` with a `RagDocumentPreview`: `previewId`, `fileName`, `contentType`, `fileSizeBytes`, `extractedCharacterCount`, `estimatedTokenCount`, `contentTruncated`, `chunkCount`, `chunks[]` (`index`, `content`, `tokenCount`, `sectionPath`, `isTruncated`), `suggestions` (`suggestedTitle`, `suggestedKeywords`, `suggestedDescription`, `descriptionSource`, `llmAvailable`: true only when `Rag:MetadataSuggestions:LlmDescriptionEnabled` is on and a chat client resolves for the tenant, so it agrees with the description route below), `warnings` and `expiresAt`. A preview expires; `404` for an unknown collection, `503` when the preview service reports an invalid operation (for example a missing dependency of the chosen strategy), `400` for an unsupported file or invalid chunking values.

**Description suggestion:** body `{ "maxCharacters": 500, "language": null }` (both optional; `maxCharacters` below 1 is a `400`). `200` with `previewId`, `description`, `confidence`, `evidence`, `model`, `source` and `usage` (`inputTokens`, `outputTokens`). `404` for an unknown preview, `409` when the preview expired (`PreviewExpired`) or LLM descriptions are disabled or no chat model is configured for the tenant (the cases where the preview reports `llmAvailable: false`), `502` when the model answer is invalid and `504` on timeout.

**Batch import:** `multipart/form-data` with repeated `files`, the optional `policyId` and the optional chunking fields above. Each file is checked against the tenant's import settings; the response is the list of per-file results (`fileName`, `succeeded`, `documentId`, `chunkCount`, `warning`, `error`, `status`, and for a file whose content the collection already holds `code` and `existingDocumentId`) with `200`, and a violation is a `400` naming the file or the limit (a malformed file is a `400` with `document_malformed`). With background ingestion the answer is `202 Accepted` when at least one file was queued: the succeeded results carry `documentId`, `status: "Processing"` and `chunkCount: 0`.

**Background ingestion responses (`Rag:Ingestion:Background = true`).** The text-document request, the file upload and a batch import that queued a file answer `202 Accepted` with the document (`id`, `status: "Processing"`, `chunkCount: 0`, `chunksDone`, `chunksTotal`, `attempt`) instead of `201`/`200` with a `Ready` document; the recovery worker indexes it from its stored content and the document list shows `chunksDone` / `chunksTotal` while it runs, then `Ready`, or `Failed` with `error` (retry with `POST /api/admin/rag/documents/{id}/retry`). A `Processing` document is not searchable. The answer follows the returned document, so a host that keeps the switch off, or whose catalog does not support claims, keeps answering `201`/`200`. `PUT /api/admin/rag/documents/{id}` stays synchronous. Clients should treat `202` and `201` as success and poll the list for the final status. See [RAG background ingestion](../rag/index.md#background-ingestion).

**Import settings:** `GET` returns the tenant's `RagImportSettings` (defaults: `maxUploadBatchSize` 10, `maxFileSizeMb` 25, `allowedExtensions` `.txt`, `.md`, `.csv`, `.json`, `.html`, `.pdf`, `.docx`, `.xlsx`). `PUT` replaces them with `{ "maxUploadBatchSize": 10, "maxFileSizeMb": 25, "allowedExtensions": [".txt", ".md"] }`; batch size and file size must be at least 1 and every extension must start with a dot, otherwise `400`.

### RAG document upload errors

The shared [document extraction guide](../documents/index.md#parser-behavior-and-limits) records the parser limits and error mapping. A file the parsers cannot read (a ZIP-guard rejection, a non-ZIP `.docx`, a valid ZIP that is not an Office file, a corrupt `.xlsx`, `.xls` or `.pdf`) answers `400` with `{ "code": "document_malformed", "message": "..." }` on `POST /api/fileupload/parse`, RAG upload, RAG preview and RAG batch import. A batch import with a malformed file answers `400` naming the file and imports none of the files. Faults unrelated to the file keep their mapping (for example preview answers `503` when the preview service reports an invalid operation). Clients that matched the earlier `500` on these routes now receive `400`.

### Search Preview

| Method | Endpoint | Description |
| --- | --- | --- |
| `POST` | `/api/admin/rag/collections/{id}/search` | Search a collection |

**Request body:**
```json
{
  "query": "privileged access review",
  "limit": 5
}
```

**Response `200 OK`:** `RagQueryResult[]`

---

## Admin — Integrations (`/api/admin/integrations`)

### API Tools

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/integrations/api-tools` | List API tools (headers masked) |
| `POST` | `/api/admin/integrations/api-tools` | Create API tool |
| `PUT` | `/api/admin/integrations/api-tools/{toolId:guid}` | Update API tool |
| `DELETE` | `/api/admin/integrations/api-tools/{toolId:guid}` | Delete API tool |
| `POST` | `/api/admin/integrations/api-tools/{toolId:guid}/test` | Test an API tool |

**Create/Update request body:**
```json
{
  "name": "Weather API",
  "description": "Get current weather",
  "httpMethod": "GET",
  "endpointTemplate": "https://api.example.com/weather?city={{city}}",
  "bodyTemplate": null,
  "contentType": "application/json",
  "headers": { "X-Correlation-Id": "{{city}}" },
  "authentication": { "type": "Bearer", "secretKey": "weather-api-token" },
  "parameters": [
    { "name": "city", "description": "City name", "type": "string", "isRequired": true, "defaultValue": null }
  ],
  "isEnabled": true,
  "risk": "ReadOnly",
  "requiresApproval": false,
  "requiredRoles": [],
  "requiredPermissions": [],
  "timeoutSeconds": 30,
  "annotation": "Looking up weather in ${city}",
  "executionMode": "Inline"
}
```

`executionMode` is `Inline` (the call runs in the model turn) or `Background` (the call is recorded as a durable action and the model gets an action id at once; see [Background tools](../runtime/background-tools.md)). Omitted or `null` keeps the stored mode on update and means `Inline` on create; a tool saved before the field existed reads as `Inline`. The list and read responses return it.

`annotation` is the optional activity label the chat shows while the tool runs (the admin field "Activity label"). It is trimmed; at most 200 characters; every `${name}` must start with a declared parameter name; otherwise `400`. On create, blank or omitted means none and the chat shows `Using <tool name>`. On update, an omitted or `null` `annotation` keeps the stored label (like `authentication`), and only an empty or blank string clears it. A kept label is checked against the updated parameters, so removing a parameter that the label names needs a new or empty `annotation`. It appears in the tool responses.

`authentication` names the credential by the key of a tenant secret (see `/api/admin/secrets`); the value is read when the tool is called and never appears in a response. `type` is `None`, `Bearer` (sent as `Authorization: Bearer <secret>`), `ApiKey` (the secret is the value of the header in `headerName`) or `Basic` (`username` plus the secret as the password). A secret that does not exist for the tenant answers `400`. Binding a secret (a type other than `None` with a `secretKey`), changing the endpoint of a tool that carries one, and testing such a tool need `lari.secrets.manage` as well as `lari.integrations.manage` (`403 permission_required` naming `lari.secrets.manage`); the same holds for an MCP server's authentication, secret environment variables, OAuth client secret and target (URL, command, arguments, working directory, environment) and for discovering the tools of a server that carries a secret. Clearing a binding and tools without a secret need the integration permission alone. On update, omitting `authentication` keeps the stored one and `{ "type": "None" }` removes it. A header that holds a credential as its value is moved into a secret automatically the first time the tool is read; see [Secret references](../security/index.md#secret-references-for-api-tools-and-mcp-servers).

**Test request body:**
```json
{
  "arguments": "{\"city\": \"São Paulo\"}"
}
```

### MCP Servers

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/integrations/mcp-servers` | List MCP servers |
| `POST` | `/api/admin/integrations/mcp-servers` | Register MCP server |
| `PUT` | `/api/admin/integrations/mcp-servers/{serverId:guid}` | Update MCP server |
| `DELETE` | `/api/admin/integrations/mcp-servers/{serverId:guid}` | Delete MCP server |
| `POST` | `/api/admin/integrations/mcp-servers/{serverId:guid}/discover` | Discover tools |
| `PUT` | `/api/admin/integrations/mcp-servers/{serverId:guid}/tools/{exposedToolName}` | Update tool policy |
| `GET` | `/api/admin/integrations/mcp-servers/{serverId:guid}/oauth` | OAuth connection status (needs the operator switch) |
| `POST` | `/api/admin/integrations/mcp-servers/{serverId:guid}/oauth/preview` | Review the sign-in (discovery only) |
| `POST` | `/api/admin/integrations/mcp-servers/{serverId:guid}/oauth/authorize` | Start the sign-in and get the authorization address |
| `POST` | `/api/admin/integrations/mcp-servers/oauth/callback` | Complete the sign-in (the console callback page posts here) |
| `POST` | `/api/admin/integrations/mcp-servers/{serverId:guid}/oauth/callback` | Complete the sign-in for a known server |
| `POST` | `/api/admin/integrations/mcp-servers/{serverId:guid}/oauth/disconnect` | Revoke (best effort) and delete the connection |

**Register request body:**
```json
{
  "name": "My MCP Server",
  "command": "node",
  "arguments": "server.js",
  "workingDirectory": "/path/to/server",
  "isEnabled": true,
  "transport": "stdio",
  "environmentVariables": { "LOG_LEVEL": "debug" },
  "secretEnvironmentVariables": { "GITHUB_TOKEN": "github-token" }
}
```

`transport` is `stdio` (the default), `http` (MCP Streamable HTTP) or `sse` (the earlier HTTP with SSE); another value answers `400`. A `stdio` server needs `command` and takes no `url` or `authentication`. `environmentVariables` holds plain values, which the response masks. `secretEnvironmentVariables` maps a variable name to the key of a tenant secret, resolved when the process starts and never returned. On update, omitting `secretEnvironmentVariables` keeps the stored references and an empty object clears them.

**Remote server request body (`http` or `sse`):**
```json
{
  "name": "Docs MCP",
  "transport": "http",
  "url": "https://mcp.example.com/mcp",
  "authentication": { "type": "Bearer", "secretKey": "docs-mcp-token" },
  "isEnabled": true
}
```

A remote server needs `url` and takes no `command`, `arguments`, `workingDirectory` or environment (`400`). The URL must be an absolute https URL without user info, query or fragment, and its host must be allowed by the host operator in `Lari:Runtime:Mcp:AllowedHosts` (an empty list means no remote server; `http` only for a loopback host listed by its exact name with `Lari:Runtime:Mcp:AllowInsecureLoopback`); the `400` message names the setting. `authentication` is optional and is `Bearer` (sent as `Authorization: Bearer <secret>`) or `ApiKey` (the secret is the value of the header in `headerName`), with `secretKey` naming a secret of the tenant; `Basic` is `400` for MCP servers. The value is read from the secret store for every request and never appears in a response. On update, omitting `authentication` keeps the stored one and `{ "type": "None" }` clears it; changing the transport, the URL or the authentication clears the discovered tools. The response carries `url` and `authentication` (the secret key only). See [MCP servers](../runtime/mcp-servers.md).

**OAuth sign-in (off unless the operator sets `Lari:Runtime:Mcp:OAuth:Enabled`).** Instead of `authentication`, a remote server may carry:
```json
{
  "name": "Docs MCP",
  "transport": "http",
  "url": "https://mcp.example.com/mcp",
  "oauth": { "clientId": null, "clientSecretKey": null, "scopes": "docs:read" },
  "isEnabled": true
}
```
`oauth` and `authentication` are exclusive (`400`), `stdio` servers take no `oauth`, and with the switch off any `oauth` block is `400` and every route below answers `404`. `clientId` (optional) names a pre-registered client and `clientSecretKey` the tenant secret holding its client secret; without a `clientId` the host registers a client when the operator allows it and the provider offers it. The server in every response then carries `oauth` (`clientId`, `clientSecretKey`, `scopes`, `registration`: `auto` or `preRegistered`) and, when the switch is on, `oauthStatus`: `status` (`NotConnected`, `Connected`, `NeedsAuthorization`, `Failed`), `issuerHost`, `scopes`, `connectedAt`, `connectedBy`, `accessTokenExpiresAt`, `lastRefreshAt`, `hasRefreshToken`, `registration`, `lastError` and `requiredScopes`. No response carries a token, a code or a client secret.

- `GET …/{serverId}/oauth` returns `oauthStatus`.
- `POST …/{serverId}/oauth/preview` with an optional `{ "scopes" }` returns `serverName`, `serverUrl`, `issuer`, `issuerHost`, `authorizationHost`, `scopes`, `registration` (`dynamic` or `preRegistered`), `redirectUri` and `refreshExpected`; it contacts the metadata addresses only and registers nothing.
- `POST …/{serverId}/oauth/authorize` with an optional `{ "scopes" }` registers the client if needed, stores one single-use attempt and returns `authorizationUrl`, `attemptId` and `expiresAt`. The console opens `authorizationUrl`.
- `POST …/oauth/callback` and `POST …/{serverId}/oauth/callback` take `{ "code", "state", "iss" }` or `{ "error", "errorDescription", "state" }` (what the callback page `/oauth/mcp/callback` received) and return the status. The server-less route serves the page, which does not know the server; the attempt is found by its `state`, and the route with the id also checks that the attempt belongs to that server. A replayed, expired, foreign (another user, tenant or server) or mismatched callback is `400` with `{ "message" }`.
- `POST …/{serverId}/oauth/disconnect` revokes the tokens at the authorization server (best effort), deletes them and returns the status. Deleting the server does the same.

All routes need the administrator role and act inside the tenant of the session; an unknown server, or one of another tenant, is `404`. A server that needs authorization again fails its tool calls and its discovery with a message that names the server. See [OAuth sign-in](../runtime/mcp-servers.md#oauth-sign-in) and [the security model](../security/index.md#oauth-sign-in-of-remote-mcp-servers).

**Update tool policy request body:**
```json
{
  "isEnabled": true,
  "risk": "Write",
  "requiresApproval": true,
  "requiredRoles": ["Developer"],
  "requiredPermissions": ["lari.tools.execute"],
  "annotation": "Reading ${path}",
  "executionMode": "Inline"
}
```

`executionMode` (`Inline` or `Background`) is stored per tool like `annotation`: omitted or `null` keeps the stored mode, discovering the server again keeps it, and a tool stored before the field existed reads as `Inline`.

`annotation` is the optional activity label of the tool (see [API tools](#api-tools)): trimmed, at most 200 characters (`400` when longer). An omitted or `null` `annotation` keeps the stored label; only an empty or blank string clears it. Discovering the server again keeps it. `${name}` placeholders are not checked against the server's schema.

---

## Admin — Placeholders (`/api/admin/placeholders`)

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/placeholders` | List tenant placeholders |
| `GET` | `/api/admin/placeholders/reserved-names` | List reserved system names |
| `GET` | `/api/admin/placeholders/catalog` | List registered tenant, system and currently resolvable runtime placeholders |
| `POST` | `/api/admin/placeholders` | Create placeholder |
| `PUT` | `/api/admin/placeholders/{name}` | Update placeholder |
| `DELETE` | `/api/admin/placeholders/{name}` | Delete placeholder |

**Create/Update request body:**
```json
{
  "name": "company-name",
  "description": "The company name",
  "source": "Fixed",
  "value": "Acme Corp",
  "toolName": null,
  "toolArguments": null,
  "defaultValue": null
}
```

See [Placeholders](../placeholders/index.md) for the complete system documentation.

---

## Admin — Prompts (`/api/admin/prompts`)

Prompt endpoints manage tenant-owned reusable prompt templates. The tenant is
read from the authenticated claims; it cannot be supplied by the request body.
Every route needs `lari.agents.manage`.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/prompts?ownerModule={name}` | List effective shared and tenant prompts; the filter is optional |
| `GET` | `/api/admin/prompts/{key}` | Read one effective prompt |
| `POST` | `/api/admin/prompts` | Create a tenant prompt |
| `PUT` | `/api/admin/prompts/{key}` | Update a tenant prompt and increment its version |
| `DELETE` | `/api/admin/prompts/{key}` | Delete a tenant override |

`GET` accepts the optional `ownerModule` filter. Prompt content can compose
another prompt with `${{prompt:research.operating-principles}}`; nested references
are expanded before provider invocation and cycles fail fast.

**Create/update request body:**

```json
{
  "key": "research.discovery-brief",
  "displayName": "Research summary",
  "description": "Evidence-aware structure for initial account research.",
  "content": "Use only retrieved evidence. Separate facts, hypotheses, and open questions.",
  "ownerModule": "prompts",
  "tags": ["research", "summary"],
  "isEnabled": true
}
```

Prompt definitions are tenant-scoped and expanded by the runtime before model
invocation; the endpoint contract above is the host API surface for managing
them. See the [Prompt catalog guide](../prompts/index.md) for expansion,
module seeds, and persistence details.

---

## Admin — Memory (`/api/admin/memory-policy`, `/api/admin/memory/ranking-policy`, `/api/admin/memory/policies`, `/api/admin/memory/embedding`)

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/memory-policy` | Get memory governance policy (tenant or per-agent) |
| `PUT` | `/api/admin/memory-policy` | Update memory governance policy |
| `GET` | `/api/admin/memory-policy/audit` | List memory audit entries |
| `GET` / `PUT` | `/api/admin/memory/ranking-policy` | Read or replace the tenant or per-agent ranking policy |
| `GET` / `POST` | `/api/admin/memory/policies` | List or create named memory search templates |
| `GET` / `PUT` / `DELETE` | `/api/admin/memory/policies/{policyId}` | Read, update or delete one template |
| `GET` | `/api/admin/memory/embedding/status` | The embedding in use, what waits for a re-embedding, the current run and the vector queue |
| `POST` | `/api/admin/memory/embedding/reindex` | Start a re-embedding or a backfill |
| `POST` | `/api/admin/memory/embedding/reindex/cancel` | Cancel the active run |
| `GET` | `/api/admin/memory/embedding/jobs` | List the vector jobs of the tenant |
| `POST` | `/api/admin/memory/embedding/jobs/requeue` | Put failed and dead vector jobs back to pending |

Every route needs `lari.knowledge.manage`. The embedding routes are described under [Admin — Memory embedding](#admin--memory-embedding-apiadminmemoryembedding).

Both `GET` and `PUT` accept an optional `agentId` query parameter. When omitted, the tenant-wide policy is returned or updated. When provided, the policy applies to that specific agent with fallback to the tenant policy if no agent override exists.

### `PUT /api/admin/memory-policy`

**Query parameters:**
| Parameter | Type | Description |
| --- | --- | --- |
| `agentId` | Guid? | Optional agent scope for the policy |

**Request body:**
```json
{
  "isEnabled": true,
  "retentionDays": 30,
  "graphExtraction": {
    "enabled": "inherit",
    "provider": "anthropic",
    "model": "claude-haiku",
    "verificationProvider": null,
    "verificationModel": null,
    "verificationMode": "Relations",
    "minConfidence": 0.7
  },
  "embedding": { "module": "google-gemini", "model": "gemini-embedding-001", "dimensions": 768 }
}
```

`embedding` is the embedding of the memory vector tier, for the tenant-wide policy only. Leaving it out keeps what is stored; a section with every field empty clears it so the host default applies (`Rag:DefaultEmbeddingModule`, `Memory:EmbeddingDimensions`). `module` is a model provider module with embeddings that is enabled for the tenant, `model` is typed (there is no catalog of embedding models), `dimensions` is 1 to 8192. A change that does not match the vectors the tenant already holds is refused with `409` `{ "code", "message", "current", "requested" }` where `code` is `memory_embedding_change_requires_reindex` (start a re-embedding first) or `memory_embedding_reindex_in_progress` (a run is active); `current` and `requested` are the profiles `{ module, model, dimensions, generation, description }`. A wrong selection is a `400` with `invalid_embedding`, `invalid_dimensions`, `unknown_embedding_module`, `embedding_module_not_enabled` or `embedding_tenant_only` (a section sent with an `agentId`). A change is recorded in the security audit trail as `MemoryEmbeddingPolicyChanged`. See [Embeddings and the vector tier](../core/budgets-memory-identity.md#embeddings-and-the-vector-tier).

`graphExtraction` is the memory graph extraction section, for the tenant-wide policy only (the response of an agent-scoped policy has it as `null`). Leaving it out keeps what is stored; `null` or a section with every field empty (`enabled` `inherit`) clears it so the host settings apply. `enabled` is `inherit`, `on` or `off`; the host switch `Memory:Graph:Enabled` stays the master switch, so `on` cannot enable the extraction on a host that has it off. `verificationMode` is `Off`, `Relations` or `All`; `minConfidence` is 0 to 1. Needs `lari.knowledge.manage`. See [Memory graph](../core/budgets-memory-identity.md#memory-graph) for the resolution order.

A wrong selection answers `400` with `{ "code", "message" }`: `invalid_enabled`, `invalid_verification_mode`, `invalid_min_confidence`, `invalid_selection` (a name longer than 200 characters), `model_needs_provider`, `unknown_provider` (not a registered model provider module), `provider_not_enabled` (not enabled for the tenant), `provider_not_configured` (its client cannot be created), `unknown_model` (not offered by the provider; checked only when the provider lists its models), and `graph_extraction_tenant_only` (a section sent with an `agentId`). Nothing is stored when the request is refused. A change of the section is recorded in the security audit trail as `MemoryGraphPolicyChanged`.

Set `retentionDays` to `null` to disable automatic expiration.
The retention sweep currently applies tenant-wide policy rows only; an
agent-scoped `retentionDays` value is stored but does not trigger expiry.

Search configuration uses separate routes: named policy templates are
managed under `/api/admin/memory/policies`, and ranking settings under
`/api/admin/memory/ranking-policy`. See the [host API route table](../web/host-api.md#endpoint-contract)
and [memory configuration guide](../core/budgets-memory-identity.md#search-configuration).

### `GET /api/admin/memory-policy/audit`

List tenant memory activity audit entries. Despite the route's `memory-policy`
segment, this endpoint reads the `IMemoryAuditStore`: entries record memory
writes, searches and deletions, not governance-policy changes. Deleted writes
have their stored content excerpt replaced with `[deleted]`, and search entries whose query excerpt was erased with the user or aged out by the tenant retention window show `[redacted]` with `deletedAt` set.

**Query parameters:**
| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `userId` | string? | — | Filter to a specific user |
| `limit` | int | 50 | Max entries returned (capped at 500) |

**Response `200 OK`:** array of audit entries.

### `GET /api/admin/memory-policy`

**Response `200 OK`:** `{ "tenantId": "default", "agentId": null, "isEnabled": true, "retentionDays": 30, "updatedAt": "...", "updatedBy": "..." }`. `retentionDays` is `null` when memories do not expire. For the tenant-wide policy the response also has `graphExtraction` (`null` when nothing is set; otherwise `enabled`, `provider`, `model`, `verificationProvider`, `verificationModel`, `verificationMode`, `minConfidence`) and `embedding`: the stored `module`, `model` and `dimensions` plus `effective` (the profile in use, with its `generation` and `source`), `pending` (the profile that waits for a re-embedding, or `null`), `hostDefault`, `hostDefaultChanged` and `hasVectorData`; the same fields as the `status` route of [Admin — Memory embedding](#admin--memory-embedding-apiadminmemoryembedding). An agent-scoped policy has `graphExtraction` and `embedding` as `null`. `PUT` returns the same shape and answers `400` when `retentionDays` is below 1.

### `GET /api/admin/memory/ranking-policy`, `PUT /api/admin/memory/ranking-policy`

The older tenant or per-agent search policy (`MemoryRankingPolicy`); both routes accept the optional `agentId` query parameter described above. The ranking policy is used when an agent has no bound `memoryPolicyId` template; see [Search configuration](../core/budgets-memory-identity.md#search-configuration).

**Request body (`PUT`):**
```json
{
  "strategy": "ScoreMerge",
  "topKPerBackend": 20,
  "finalTopK": 5,
  "minScore": null,
  "recencyHalfLifeHours": 0,
  "importanceWeight": 0,
  "tierWeights": { "fulltext": 0.3, "vector": 0.6, "graph": 0.1 },
  "rrfK": 60,
  "enableCrossEncoderRerank": false,
  "rerankModelId": null,
  "rerankCandidates": 20,
  "autoInjectIntoContext": false,
  "autoInjectTokenBudget": null,
  "autoInjectUsePreviousMessage": true
}
```

`PUT` replaces the whole policy: a field that is left out goes back to its default, so a client sends every field it wants to keep (including `minScore` and `rerankModelId`). `strategy` is a `MemoryRankingStrategyKind` name: `ScoreMerge`, `RecencyImportance`, `WeightedFusion`, `ReciprocalRankFusion` or `GraphBoosted`. The bounds are the same as for the templates (one validation serves both routes); a violation is a `400` with `{ "message" }`:

| Field | Bound |
| --- | --- |
| `topKPerBackend` | 1 to 50 |
| `finalTopK` | 1 to 20 |
| `minScore` | 0 to 1, or `null` for no floor; a floor on each memory's best raw tier score, applied before the ranking |
| `recencyHalfLifeHours` | not negative |
| `importanceWeight` | 0 to 1 |
| `tierWeights` | keys `fulltext`, `vector`, `graph` (case-insensitive), values 0 to 1; ignored by `ScoreMerge` and `RecencyImportance` |
| `rrfK` | 1 to 1000 (default 60 when `null`) |
| `rerankModelId` | the name of a registered chat client; an unknown name is refused, listing the registered ones |
| `rerankCandidates` | 1 to 50 (default 20 when `null`) |
| `autoInjectTokenBudget` | 1 to 4000 (default 1000 when `null`) |

`enableCrossEncoderRerank` and `rerankModelId` keep their names; the feature is "Rerank with a model" (see [Rerank with a model](../core/budgets-memory-identity.md#rerank-with-a-model)).

**Response `200 OK`** (`GET` and `PUT`): the stored policy (`tenantId`, `agentId`, `strategy` as a string and every field above) plus what the search would really use on this host:

```json
{
  "strategy": "GraphBoosted",
  "effective": {
    "source": "tenant",
    "templateId": null,
    "strategy": "GraphBoosted",
    "resolvedStrategy": "ScoreMerge",
    "strategyDegradedReason": "graph_recall_disabled",
    "topKPerBackend": 20, "finalTopK": 5, "minScore": null,
    "recencyHalfLifeHours": 0, "importanceWeight": 0,
    "enableCrossEncoderRerank": false, "rerankModelId": null, "rerankModelRegistered": true,
    "autoInjectIntoContext": false, "autoInjectUsePreviousMessage": true, "autoInjectTokenBudget": 1000,
    "rrfK": 60, "rerankCandidates": 20,
    "tierWeights": { "fulltext": 0.3, "vector": 0.6, "graph": 0.1 }
  },
  "graphRecall": { "enabled": false },
  "rerankClients": ["anthropic", "google-gemini"],
  "strategies": [ { "name": "ScoreMerge", "registered": true, "runs": "ScoreMerge", "degradedReason": null } ],
  "limits": { "maxTopKPerBackend": 50, "maxFinalTopK": 20, "maxRerankCandidates": 50, "maxAutoInjectTokenBudget": 4000, "minRrfK": 1, "maxRrfK": 1000 }
}
```

`effective` is resolved the way a search resolves it: the memory policy template bound to the agent wins (`source` `template`), then the agent row (`agent`), then the tenant row (`tenant`), then the defaults (`default`); its numbers are the values the search uses (defaults filled in, limits applied). `resolvedStrategy` is the strategy that would run and `strategyDegradedReason` says why it differs from the requested one: `graph_recall_disabled` or `ranker_not_registered`; it is `null` when the strategy runs as asked. `graphRecall.enabled` is the host's `Memory:Graph:Recall:Enabled` (with the memory graph on), `rerankClients` are the registered chat client names a rerank model can be chosen from, `strategies` lists each strategy with whether its ranker is registered and what it runs as, and `limits` are the bounds of the host.

### Memory search templates (`/api/admin/memory/policies`)

Named, tenant-owned `MemoryPolicy` templates that an agent binds with `memoryPolicyId`.

**Create/update request body (`POST`, `PUT`):**
```json
{
  "name": "balanced-memory",
  "description": "Full-text and vector recall",
  "config": {
    "activeTiers": ["FullText", "Vector"],
    "strategy": "ScoreMerge",
    "topKPerBackend": 20,
    "finalTopK": 5,
    "minScore": null,
    "recencyHalfLifeHours": 0,
    "importanceWeight": 0,
    "tierWeights": null,
    "rrfK": null,
    "enableCrossEncoderRerank": false,
    "rerankModelId": null,
    "rerankCandidates": null,
    "autoInjectIntoContext": false,
    "autoInjectTokenBudget": null,
    "autoInjectUsePreviousMessage": true
  }
}
```

`name` is required, at most 120 characters and unique (case-insensitive) within the tenant. Valid tiers are `FullText`, `Vector` and `Graph`, and at least one is required. An omitted `config` or an omitted `config` field takes the `MemoryConfig` default (`FullText` tier, `ScoreMerge`, 20 per backend, 5 final). The bounds are those of the ranking policy above: `topKPerBackend` 1 to 50, `finalTopK` 1 to 20, `minScore` and `importanceWeight` between 0 and 1, `recencyHalfLifeHours` not negative, `tierWeights` keys `fulltext`, `vector`, `graph` with values 0 to 1 (at least one active tier above 0), `rrfK` 1 to 1000, `rerankCandidates` 1 to 50, `rerankModelId` a registered chat client, `autoInjectTokenBudget` 1 to 4000. `POST` returns `201` with the template (`id`, `tenantId`, `name`, `description`, `config`, `updatedAt`, `updatedBy`), `PUT` returns `200`, `404` for an unknown template, `400` for a validation error and `409` `{ "message" }` for a duplicate name. The default stores are in-memory; see [Budgets, Memory & Identity](../core/budgets-memory-identity.md#search-configuration) for durability.

---

## Admin — Memory embedding (`/api/admin/memory/embedding`)

The embedding of the memory vector tier: what the tenant uses, what waits for a re-embedding, the runs that re-embed or backfill the memories, and the queue of vector jobs. Everything is scoped to the tenant of the caller. Every route needs `lari.knowledge.manage`; every change is written to the security audit trail (identifiers, counts and codes, never memory text). The embedding itself is chosen in the `embedding` section of `PUT /api/admin/memory-policy`. See [Embeddings and the vector tier](../core/budgets-memory-identity.md#embeddings-and-the-vector-tier).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/memory/embedding/status` | The embedding in use, the policy, the pending change, the current or last run with its progress and the queue |
| `POST` | `/api/admin/memory/embedding/reindex` | Start a re-embedding or a backfill (`202`) |
| `POST` | `/api/admin/memory/embedding/reindex/cancel` | Cancel the active run |
| `GET` | `/api/admin/memory/embedding/jobs` | List the vector jobs of the tenant |
| `POST` | `/api/admin/memory/embedding/jobs/requeue` | Put failed and dead vector jobs back to pending |

### `GET /api/admin/memory/embedding/status`

**Response `200 OK`:** `active` (the profile `{ module, model, dimensions, generation, description }` in use, `null` until the first vector is written), `policy` (the stored `{ module, model, dimensions }`), `effective` (what the vector tier uses at present, with its `source`: `active` when a profile is recorded, else `policy` or `host`), `pending` (the profile the policy asks for when it differs from `active`, so a re-embedding is needed; else `null`), `hostDefault` (`{ module, dimensions }` from `Rag:DefaultEmbeddingModule` and `Memory:EmbeddingDimensions`), `hostDefaultChanged` with a `hostDefaultWarning` when the policy leaves the module or the dimensions to the host and the host default is no longer what the recorded profile used (the recorded embedding stays in use), `hasVectorData`, `run` (the current or last run: `id`, `mode` `reindex` or `backfill`, `state`, `target`, `startedBy`, `createdAt`, `updatedAt`, `completedAt`, `enqueued`, `enumerationDone`, `catchUpDone`, `cancelRequested`, `errorCode`), `progress` (`enqueued`, `pending`, `running`, `failed`, `dead`, `done`, `percent` of the jobs of the run's generation) and `queue` (`pending`, `running`, `failed`, `dead` of the tenant, `oldestPendingAgeSeconds` of the whole host, `deadRetentionDays`).

### `POST /api/admin/memory/embedding/reindex`

**Request body:** `{ "mode": "reindex" | "backfill", "embedding": { "module", "model", "dimensions" } }`. `reindex` re-embeds every live memory into a target generation with the embedding of the request (saved into the memory policy once the run is recorded) or, without `embedding`, of the saved policy, then switches; the tenant keeps searching with the old vectors until then. `backfill` embeds, into the active generation, the memories whose write did not reach the vector tier; it takes no `embedding`.

**Response `202 Accepted`:** the run. **Errors:** `400` `invalid_mode`; `400` `embedding_not_allowed` (an `embedding` sent with `backfill`); `400` with the embedding selection codes (`invalid_embedding`, `invalid_dimensions`, `unknown_embedding_module`, `embedding_module_not_enabled`); `400` `nothing_to_reindex` (the embedding is the one in use, or no vector was written yet); `409` `reindex_already_running` (with the active run); `409` `vector_tier_inactive` (a backfill without an enabled vector storage module); `409` `state_conflict` (the state changed while starting; retry).

### `POST /api/admin/memory/embedding/reindex/cancel`

Asks the active run to stop. The service removes its jobs, records the target generation as a generation to drop (its collections are dropped after `Memory:EmbeddingReindex:OldGenerationGrace` and again until the drop succeeds) and ends the run as `Cancelled`; the tenant keeps the embedding it has. A run that stopped on dead jobs (`Failed`) can be cancelled too; starting a new re-embedding over it abandons it the same way. **Response `200 OK`:** the run. `409` `no_active_run` when there is none.

### `GET /api/admin/memory/embedding/jobs`

The vector jobs of the tenant. **Query parameters:** `state` (comma-separated list of `Pending`, `Running`, `Failed`, `Dead`, `Done`), `generation`, `limit` (1 to 100, default 25) and `offset`. **Response `200 OK`:** `{ "limit", "offset", "items": [ { "id", "userId", "memoryId", "generation", "kind", "state", "attempts", "nextAttemptAt", "createdAt", "updatedAt", "errorCode", "reason" } ] }`. A job carries error codes and reasons only, never memory text. `userId` and `memoryId` (which user a memory belongs to) are returned only to a caller who also has `lari.memories.read_all`, like the memory graph routes; without it both are `null` (the job `id` still works for the requeue). `400` `invalid_paging` or `invalid_state`.

### `POST /api/admin/memory/embedding/jobs/requeue`

**Request body:** `{ "jobIds": ["..."] }`; with no body, or without the `jobIds` member, every failed and dead job of the tenant is requeued, at most 1000 per call. A `jobIds` list that is empty or holds only blank ids is refused (`400` `invalid_request`, so a blank id never turns into "everything"), as are more than 1000 ids. **Response `200 OK`:** `{ "queued", "runResumed" }`; a run that stopped on dead jobs (`errorCode` `jobs_dead`) continues.

---

## Admin — Usage Analytics (`/api/admin/analytics/usage`)

### `GET /api/admin/analytics/usage`

Aggregated token usage and cost for the tenant, built from the usage ledger (every chat call, plus RAG ingestion and search, chunking, memory, entity extraction, query expansion, reranking and context summarization), the generation rows and the sessions created in the window. Each row is attributed to the user, agent and model that made the call, on the day of the call. The whole UTC days of the window that were rolled up are read from the daily rollups; every other day comes from the raw stores through in-database aggregation.

**Auth:** `lari.usage.read`

**Query parameters:**
| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `since` | DateTimeOffset? | 30 days before `until` | Start of the reporting window |
| `until` | DateTimeOffset? | now | End of the reporting window (inclusive) |
| `source` | string? | `auto` | `auto` reads rolled days from the rollups; `raw` reads the whole window from the raw stores (the diagnostic and acceptance switch: both must give the same figures). Any other value is `400` |

**Response `200 OK`:** a `UsageAnalyticsReport`: `since`, `until`, `sessionCount` (sessions created in the window), `totalTokens`, `totalCost`, `currency` (the currency with the largest cost, `USD` when nothing is priced), `currencies`, `dailyBuckets`, `byAgent` (each row has `agentId`, `agentName` and `deleted`: the agent's current name, or the name its usage rows carried when the agent no longer exists with `deleted: true`, or `null` with `deleted: true` when nobody knows it; `agentName` is `null` and `deleted` false for the unattributed bucket), `byUser`, `byModel`, `byExecution` (one row per `executor`, `provider`, `model` and agent, with `records`, `tokens`, `cost`, `unpricedRecords`, `unavailableRecords`, `estimatedRecords`; the model, agent, execution and daily groups also carry `cacheReadTokens` and `cacheWriteTokens`, additive, 0 when none), `embeddingByPurpose`, `byGeneration` (image, speech, video and avatar usage per `kind`, billed price `unit`, `provider` and `modelId`: `units`, `cost`, `records`, `unpricedRecords`, `currency`; a row with a null `unit` counts calls that could not be priced; the cost is also in `totalCost`, `dailyBuckets`, `byAgent` and `byUser`, and the units are never in `totalTokens`), `unavailableCalls` (calls that reported no usage: counted, never free, so the totals are a lower bound when above zero), `rolledDays` and `rawDays` (how many days of the window came from each path; their sum is the number of UTC days the window touches) and `ledgerTruncated` (true when a store without in-database aggregation stopped at `Billing:Analytics:MaxLedgerRows`). `totalTokens` and `totalCost` are the sum of the ledger rows plus the generation cost; the embedding and supporting-call part is also reported as `supporting` (`tokens`, `cost`, `calls`, `estimatedCalls`, `unpricedCalls`) and the same object is on every `byAgent`, `byUser` and `byModel` row, already included in its totals. `sessionCount` counts sessions created, so a user who only uploaded documents has `sessionCount` 0 and tokens from `supporting`. A row with a null `userId` or `agentId` is usage that nobody caused (for example a re-index by the system); an embedding model has its own `byModel` row. See [Billing and pricing](../core/billing-and-pricing.md#usage-analytics) for the field meanings and the named differences from the older session-based report (call day, executing user and agent, deleted sessions stay, child cost in the parent session, route provider for a CLI row).

**Errors:**
- `400` — `since` is after `until`, or `source` is not `auto` or `raw`

**Limits:** no ledger row is read into the application. MongoDB and PostgreSQL aggregate inside the database (`$group`, `GROUP BY`), so a report is not capped and memory does not grow with the window; a clean rolled day is one read of the rollup store. A host store that implements only the original members is folded through the interface defaults, at most `Billing:Analytics:MaxLedgerRows` (default 5,000,000) rows per range, and the report then sets `ledgerTruncated`. Costs in different currencies are not converted; more than one entry in `currencies` means `totalCost` adds different units. See also [Observability](../observability/index.md#usage-analytics-api).

### `GET /api/admin/analytics/usage/rollups`

The state of the daily usage rollups of the caller's tenant.

**Auth:** `lari.billing.manage`

**Response `200 OK`:** `enabled` (`Billing:Analytics:Rollups:Enabled`), `storeAvailable` (the host has a rollup store, MongoDB or PostgreSQL), `lastPassAt`, `lastVerificationAt`, `rolledDays`, `dirtyDays` (marked dirty or written in another schema version: the next pass rolls them again), `oldestRolledDay`, `newestRolledDay`, `rawPurgedBefore` (exclusive; days before it have no raw rows), `retentionRawDays` and `outboxPending` (ledger rows parked in this instance's outbox).

### `POST /api/admin/analytics/usage/rollups/recompute`

Marks the rolled days of an interval dirty so the job rebuilds them from the raw rows; a dirty day is read raw until then, so the figures never change.

**Auth:** `lari.billing.manage`

**Body:** `{ "since": "2026-11-01", "until": "2026-11-25" }` (UTC dates, both inclusive).

**Response `200 OK`:** `{ "markedDays": 25 }`.

**Errors:**
- `400` — the interval is longer than 400 days, or `since` is after `until`, or the host has no rollup store
- `409` — the interval starts before `rawPurgedBefore`: the raw rows of those days were deleted by the retention, so they cannot be rebuilt

### `POST /api/admin/analytics/usage/reprice`

Prices the token rows of the usage ledger in an interval again with the prices in force now and rewrites `cost`, `currency` and `repricedAt` of the rows that changed, in place. Generation rows stay as charged, a row with no price now keeps its cost, and a call that reported no usage is not touched. The days of the changed rows are marked dirty for the rollups (the report and the budgets read them raw until the job rebuilds them) and the action is audited (`UsageRepriced`); the export state of those days is deleted too, so the [Parquet export](../operations/usage-export.md) writes them again as a new manifest version (a no-op on a host without the export state store); a dry run writes nothing.

**Auth:** `lari.billing.manage`

**Body:** `{ "since": "2026-11-01", "until": "2026-11-25", "dryRun": true }` (UTC dates, both inclusive; `dryRun` defaults to `false`).

**Response `200 OK`:** `{ "rows": 1200, "changed": 310, "skipped": 4, "unavailable": 2, "daysMarked": 11, "dryRun": true }`.

**Errors:**
- `400` — the interval is longer than 92 days, `since` is after `until`, or the host has no usage ledger store
- `409` — the interval starts before `rawPurgedBefore`

---

## Admin — Usage Export (`/api/admin/analytics/usage/export`)

The [Parquet export](../operations/usage-export.md) of the usage ledger, the generation rows and the daily rollups of the caller's own tenant. Both routes answer `404` with `{ "error": "export_not_configured" }` when the host did not register the export (no export state store). `POST` answers the same `404` when the host switched the export off with `Billing:Export:Enabled`, while `GET .../status` still answers `200` with `"enabled": false`.

### `GET /api/admin/analytics/usage/export/status`

**Auth:** `lari.billing.manage`

**Response `200 OK`:** `{ "lastRunAt": "2026-11-27T02:31:05Z", "lastSuccessAt": "2026-11-27T02:31:05Z", "lastError": null, "filesWritten": 120, "rowsWritten": 1480000, "enabled": true, "moduleEnabled": true, "datasets": ["ledger", "generation", "rollup"], "nextRunAt": "2026-11-28T02:30:00Z" }`. `filesWritten` and `rowsWritten` are totals since the first export of the tenant and count Parquet files, not manifests. `nextRunAt` is null while the tenant is not exported; a past value means the run is due.

### `POST /api/admin/analytics/usage/export`

Exports the closed days of the interval that need it (see [what is exported, and when](../operations/usage-export.md#what-is-exported-and-when)) and answers when the run ended. The action is audited (`UsageExportRun`, identifier `usage-export`).

**Auth:** `lari.billing.manage`

**Body (all fields optional):** `{ "datasets": ["ledger", "rollup"], "since": "2026-11-01", "until": "2026-11-25", "force": false }` (UTC dates, both inclusive; the datasets default to the configured ones and are limited to them; without an interval every closed day is considered; `force` writes the days again even when nothing changed).

**Response `200 OK`:** `{ "daysExported": 25, "filesWritten": 75, "rowsWritten": 310000, "errors": [] }`. A failure inside the run is listed in `errors` and the next run resumes.

**Errors:**
- `400` — an unknown or empty dataset list, an interval longer than 400 days, or `since` after `until`
- `403` — the tenant has not enabled the module `usage-export-parquet` (`{ "error": "module_not_enabled" }`)
- `404` — the export is not configured on this host
- `409` — a run of this tenant is in progress (`{ "error": "export_in_progress" }`)

---

## Admin — Security Audit (`/api/admin/security-audit`)

### `GET /api/admin/security-audit`

List security-relevant audit events for the tenant (logins, lockouts, MFA enrollment/disable,
tenant bootstrap decisions). See [Security — Audit Trail](../security/index.md) for the full list of
recorded action types.

**Auth:** `lari.audit.read`

**Query parameters:**
| Parameter | Type | Default | Description |
| --- | --- | --- | --- |
| `userId` | string? | — | Filter to a specific user |
| `limit` | int | 50 | Max entries returned (capped at 500) |

**Response `200 OK`:** array of audit entries.

---

## Admin — Secrets (`/api/admin/secrets`)

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/secrets` | List secret keys for the tenant |
| `POST` | `/api/admin/secrets` | Create or replace an encrypted secret |
| `DELETE` | `/api/admin/secrets/{key}` | Delete a secret |

Every route needs `lari.secrets.manage`. Values are encrypted with `ISecretEncryptionService` before they reach `ISecretStore` and are never returned. A token with no tenant claim is answered `401` (`[RequireTenantClaim]`); there is no `default` or empty-tenant fallback.

### `GET /api/admin/secrets`

**Response `200 OK`:** `string[]` of key names, for example `["OPENROUTER_API_KEY"]`.

### `POST /api/admin/secrets`

**Request body:**
```json
{
  "key": "OPENROUTER_API_KEY",
  "value": "secret-value"
}
```

**Response `204 No Content`.** `400` (a plain string body, `Key and value are required.`) when either field is blank. Reference a stored secret from admin-authored templates with `${{secret:key}}` (see [Placeholders](../placeholders/index.md#trust-boundary)).

### `DELETE /api/admin/secrets/{key}`

**Response `204 No Content`**, or `404` when the key does not exist.

---

### System status (`/api/admin/system/status`)

`GET /api/admin/system/status` (`lari.status.view`) feeds the Status tab of System status. It reads existing services, a cache and the results of background probes; it probes no dependency itself, and the only store reads are the counts of the approvals contributor (cached for 15 seconds). It returns names, counts and times only (no key, connection string or endpoint with credentials: an endpoint is reduced to its host name).

```json
{
  "generatedAt": "2026-11-26T10:00:00Z",
  "attention": [ { "severity": "critical|warning", "code": "dependency-down", "title": "Qdrant is not reachable", "detail": "Last healthy 12 minutes ago (since this process started).", "link": "storage" } ],
  "providers": { "registered": 4, "enabled": 2, "configured": 1, "enabledWithoutConfiguration": 1, "defaultAgentProvider": "anthropic", "defaultAgentProviderName": "Anthropic", "defaultAgentModel": "..." },
  "vectorStore": { "active": "qdrant", "available": ["qdrant"] },
  "graphStore": { "active": "neo4j", "available": ["neo4j"] },
  "budgets": { "active": 3, "breached": 1 },
  "approvals": { "pendingApprovals": 2, "backgroundPending": 1, "backgroundApproved": 0, "backgroundRunning": 0 },
  "hostWithheld": false,
  "host": {
    "persistence": { "backend": "mongodb", "displayName": "MongoDB", "isDurable": true },
    "entityExtractionEnabled": true,
    "extraction": { "batchSize": 4, "maxEntitiesPerChunk": 8, "minChunkCharacters": 80, "minMentions": 2 },
    "telemetry": { "enabled": true, "otlpConfigured": true, "otlpHost": "alloy", "scrapeEnabled": true, "lokiConfigured": false, "lokiHost": null },
    "storageProvider": "storage-local",
    "accessCache": { "mode": "redis", "circuit": "closed", "feed": "healthy", "l1Entries": 12, "strict": false, "note": null },
    "mcp": { "allowedHostCount": 2, "allowedHosts": ["mcp.example.com"] },
    "build": { "version": "1.2.3", "startedAt": "2026-11-26T08:00:00Z" },
    "retention": [ { "key": "upload-files", "label": "Uploaded agent files", "seconds": 86400, "source": "Runtime:Tools:UploadRetentionHours" } ],
    "limits": { "rateLimitingEnabled": true, "runsPermitPerMinute": 30, "authPermitPerMinute": 10, "maxIterations": 8, "maxToolCalls": 16, "maxDelegationDepth": 3, "maxParallelToolCalls": 4, "maxExecutionDurationSeconds": 300, "maxIndividualToolDurationSeconds": 60, "modelStreamIdleTimeoutSeconds": 300 },
    "backup": { "monitored": true, "lastBackupAt": "2026-11-26T03:17:02Z", "ageHours": 6.7, "fileCount": 7, "severity": "ok" },
    "health": {
      "probesRunEverySeconds": 15,
      "lastHealthyIsSinceProcessStart": true,
      "items": [ { "name": "qdrant", "displayName": "Qdrant", "state": "healthy", "severity": "ok", "latencyMs": 12, "lastHealthyAt": "2026-11-26T10:00:00Z", "lastCheckedAt": "2026-11-26T10:00:00Z", "detail": "v1.20.2" } ]
    },
    "thresholds": { "latencyAmberMs": 500, "volumeFreeAmberPercent": 15, "volumeFreeRedPercent": 5, "redisMemoryAmberPercent": 80, "backupAmberHours": 24, "backupRedHours": 168 }
  },
  "unavailable": [ { "key": "backup", "reason": "timed out after 3 seconds" } ]
}
```

**Access cache.** `host.accessCache` reports the cache of the effective access ([Persistence](../persistence/index.md#access-cache-redis)): `mode` (`off`, `process` or `redis`; the default `auto` is `redis` with `ConnectionStrings:Redis` and `process` without), `circuit` (`closed` or `open`: open means the stores are answering because Redis failed), `feed` (`healthy` or `unhealthy`, `none` when the cache is off: the cross-instance invalidation subscription), `l1Entries`, `strict` and `note` (present in process mode: the worst-case delay for another instance to see a change, because without Redis no instance tells the others; `null` otherwise). With `Lari:Access:Cache:Strict` a write that changes access (a profile, the profiles of a user, an account, the default profiles) answers `503` with code `access_cache_unavailable` when its invalidation could not reach Redis; the write is refused before it is made, so nothing changed and the request can be repeated.

**Who sees what.** The tenant-level fields (`providers`, `vectorStore`, `graphStore`, `budgets`, `approvals`, `attention`) are read for the caller's tenant. `host` holds every install-wide figure (persistence, dependency health, retention, limits, backup, telemetry, MCP hosts, build) and is `null` (with `hostWithheld: true`) unless the caller holds the platform permission `lari.platform.view`; no other permission opens it, `lari.tenants.manage` included. The two parts are cached apart (15 seconds, `System:Status:CacheSeconds`): the tenant part per tenant id and the host part under one key, and the host part is only composed for a caller with the permission, so a host figure cannot reach another caller. `budgets` is `null` when no budget service is registered.

**Contributors.** The approvals, retention, limits, extraction and backup parts come from `ISystemStatusContributor` services, collected in parallel with a timeout of `System:Status:ContributorTimeoutSeconds` (default 3). A contributor that throws or does not answer in time is left out and listed in `unavailable` with a one-line reason; it never fails the call, and the field it feeds is `null`. `approvals.pendingApprovals` is the exact count of what the approvals inbox lists (a run waiting for a tool-call decision that is not decided yet); `backgroundPending`, `backgroundApproved` and `backgroundRunning` count the tenant's background actions by status. Retention and limits are read from the options instances the runtime registered, so they show what is in force; `seconds` is `null` for a setting that is off and a duration of `0` means no limit. `backup` is read from `System:Status:Backup:Directory` (a read-only mount of the dumps; the name `lari-YYYYMMDDTHHMMSSZ` gives the time, the modification time is the fallback) and says `monitored: false` when no directory is mounted.

**Health.** The `health.items` rows come from health checks tagged `status`, run by a background publisher every `System:Status:ProbePeriodSeconds` (default 15, 5 to 300; the first run 5 seconds after start) with a timeout of `System:Status:ProbeTimeoutSeconds` (default 3) each. A row exists only for a dependency that is configured: `mongodb` and `postgresql` (the persistence in use), `redis` (`ConnectionStrings:Redis`), `qdrant` (`Modules:qdrant:Host`), `neo4j` (`Modules:neo4j:Uri`), `storage` (one `ExistsAsync` of a key that is never written, on the host default provider), `loki` (`Logging:Loki:Url`, `/ready`) and `prometheus` (`System:Status:Probes:PrometheusUrl`, `/-/ready`). The probes target the host-default instance of each store: a tenant that binds its own Qdrant or Neo4j through module parameters is not probed. `state` is `healthy`, `degraded`, `unhealthy` or `unknown` (before the first probe); `lastHealthyAt` is the last time this API process saw the service healthy, so it is kept in memory, per replica, and restarts with the process (`lastHealthyIsSinceProcessStart`). A result never carries a server name, user, URL or exception message. The status-only probes are skipped by the anonymous `/health` endpoint; `/health/ready` is unchanged.

**Severity.** Every row carries a `severity` (`ok`, `amber`, `red`, `unknown`) computed on the server from `System:Status:Thresholds:*` (`LatencyAmberMs` 500, `VolumeFreeAmberPercent` 15, `VolumeFreeRedPercent` 5, `RedisMemoryAmberPercent` 80, `BackupAmberHours` 24, `BackupRedHours` 168) and the thresholds are returned in `host.thresholds`; the frontend only maps a severity to a colour.

**Needs attention.** No enabled model provider (critical), persistence in memory (critical), a probe that is unhealthy (critical `dependency-down`), degraded or slower than the latency threshold (warning `dependency-degraded`), a backup older than `BackupAmberHours` (warning `backup-old`) or `BackupRedHours` (critical `backup-very-old`) when it is monitored, a provider enabled with a required parameter empty, a non-provider module enabled with a required parameter empty, and a breached budget (warnings). The host rules reach only a caller with the platform permission. Pending approvals that wait for a long time and entity extraction being off are deliberately not rules. `link` is a hint for the frontend: `modules`, optionally `?category=`, or `storage` (the Storage and health view).

`GET /api/admin/system/status/support-report` (same authorisation) answers `text/markdown`: the build, the card values, the health rows, the thresholds and the attention list of the caller's own view, built from the same cached sections. Every field is a typed value that carries no secret, and a final pass replaces anything that looks like a password, key, bearer token or `scheme://user:password@` before the text leaves.

### Storage and health (`/api/admin/system/storage`)

`GET /api/admin/system/storage` (`lari.status.view`) feeds the Storage and health tab of System status: what each store holds (sizes, counts, the ledger and run history, free space). It is cached on the server for `System:Status:StorageCacheSeconds` (default 600, ten minutes) and the screen loads it when the tab opens; it is never polled. `POST /api/admin/system/storage/refresh` recomputes the parts the caller may see and returns the new answer; it is accepted once per `System:Status:StorageRefreshIntervalSeconds` (default 60) per part and per tenant, and another call inside that time answers `429` with a `Retry-After` header in seconds.

```json
{
  "asOf": "2026-11-26T10:05:00Z",
  "cacheSeconds": 600,
  "refreshAllowedAt": "2026-11-26T10:05:00Z",
  "tenant": { "sources": [ {
    "key": "mongodb", "displayName": "MongoDB", "state": "ok", "severity": "ok", "durationMs": 41, "note": null,
    "totals": [ { "key": "ledgerRows", "label": "Usage ledger rows", "value": 18234, "unit": "count" } ],
    "limit": null,
    "tables": [ { "key": "growthPerDay", "title": "Rows per day (last 14 days)", "truncated": false,
      "columns": [ { "key": "day", "label": "Day", "unit": null }, { "key": "ledger", "label": "Usage ledger rows", "unit": "count" } ],
      "rows": [ { "day": "2026-11-25", "ledger": 1311 } ] } ] } ] },
  "host": null,
  "hostWithheld": true
}
```

**Who sees what.** `tenant` is for every administrator and holds the tenant's own figures: the rows of the tenant in the usage ledger, the runs and the chat sessions with their growth per day (fourteen days, today included) and the oldest row, the tenant's graph counts, and the tenant's RAG collections with their documents, chunks and vector points. `host` holds the install-wide figures and is null (`hostWithheld: true`) unless the caller holds `lari.platform.view` (and nothing else: `lari.tenants.manage` does not open it). The two parts are collected and cached separately (the host part once, the tenant part per tenant), and the host part is collected only for a caller that may see it, so an install-wide figure cannot reach another caller.

**Sources.** Every card comes from an `IStorageStatisticsSource` registered by the project that owns the store, so a new source needs no change in the API or the screen. A card has a `state` (`ok`, `partial` when only the install-wide part failed, `unavailable`, `notConfigured`), a `severity` (`ok`, `amber`, `red`, `unknown`, decided on the server from `System:Status:Thresholds:*`), `totals` (`count`, `bytes` or `percent`), an optional `limit` (used against maximum), `tables` and a one-line `note`. The sources run in parallel, each with a timeout of `System:Status:StorageSourceTimeoutSeconds` (default 10) and a database command timeout of 5 seconds; a source that throws or does not answer becomes an `unavailable` card with a fixed note and never fails the call (the exception is logged, never returned). Persistence that is in memory has no source: the host part carries a `persistence` card that says so.

| Key | Tenant part | Install-wide part (`lari.platform.view`) |
| --- | --- | --- |
| `mongodb`, `postgresql` | Rows of the tenant in the usage ledger (`lari_embedding_usage` and `lari_generation_usage`), the runs and the chat sessions; growth per day; oldest row | Database size and the five biggest collections (`dbStats` and `$collStats`) or tables (`pg_database_size` and `pg_stat_user_tables`) |
| `rag` | The tenant's collections: documents, chunks (the sum of each document's chunk ids), vector points, indexed vectors and dimensions, and whether chunks and points match | none |
| `neo4j` | Entities, relationships, documents, chunks and entity types of the tenant (the explorer summary) | Install-wide node and relationship counts and the count per label; the size on disk is not reported |
| `qdrant` | none | Collections of the host-default Qdrant with points, indexed vectors, segments, dimensions, distance and status; the disk size is not available over gRPC |
| `redis` | none | Memory in use against `maxmemory` (amber above `RedisMemoryAmberPercent`, red when full), keys, evicted keys, uptime |
| `object-storage` | none | Per registered provider: files and bytes (up to `System:Status:ObjectListingMaxObjects`, default 100000, then `truncated`) and the usages that resolve to it by the host definition; a provider that cannot list sizes is "not supported" |
| `disk` | none | The local-only areas (`agent-files`, `tool-output`, `cli-workspace`, `cli-sessions`): files and bytes by a bounded walk (200000 files or 5 seconds, then truncated) and the total and free space of the volume (amber under `VolumeFreeAmberPercent`, red under `VolumeFreeRedPercent`) |

No connection string, key, bucket, endpoint or absolute path leaves: object storage and disk areas are named by usage and provider, and a volume by its mount label (`workspace`, `cli`). Object storage is reported per provider, not per usage, until each usage has its own key prefix.

## Modules (`/api/modules`, `/api/admin/modules`)

Modules are the registered packages (`ModuleDescriptor`) a tenant can enable; see [Modules](../modules/index.md).

### `GET /api/modules/enabled`

Names of the registered modules enabled for the caller's tenant: the intersection of the tenant's enablement records and the descriptors registered in this process (case-insensitive). A package whose descriptor is not registered never appears.

**Auth:** Authenticated. **Response `200 OK`:** `string[]`.

### Module enablement (`lari.system.configure`)

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/modules` | List every wired module with its enablement for the tenant. Each item has `name`, `displayName`, `category`, `description`, `requiredCategory`, `isCore`, `hostConfigurationKey` (core modules: the host setting that selected the module, for example `ConnectionStrings:Mongo`; otherwise `null`), `missingRequiredParameters` (required parameters with no host, tenant or default value), `isEnabled`, and `updatedAt`/`updatedBy` (`null` when nobody ever changed the module) |
| `GET` | `/api/admin/modules/persistence` | The backend that holds the host's core state, derived from the registered stores: `{ backend: "memory" \| "mongodb" \| "postgresql" \| "custom", displayName, isDurable, configurationKey, storeType }`; `custom` for a host-specific store or one that cannot be built. The response also carries `coverage: { durable: string[], inMemory: string[] }`, the areas of the host's state held by the selected store and those whose registered store is an in-memory one. The community host reports `mongodb` (`configurationKey` `ConnectionStrings:Mongo`, durable) when MongoDB is configured, `redis` with only Redis, and `memory` otherwise |
| `GET` | `/api/admin/system/status` | The state of the install in one call (see [System status](#system-status-apiadminsystemstatus)) |
| `GET` | `/api/admin/system/status/support-report` | The same view as Markdown for a support request, with no secret in it (see [System status](#system-status-apiadminsystemstatus)) |
| `GET` | `/api/admin/system/storage` | What each store holds, cached for ten minutes; the install-wide part needs `lari.platform.view` (see [Storage and health](#storage-and-health-apiadminsystemstorage)) |
| `POST` | `/api/admin/system/storage/refresh` | Recompute the storage figures now; once a minute per part and tenant, else `429` with `Retry-After` |
| `PUT` | `/api/admin/modules/{name}` | Enable or disable a module for the tenant |
| `GET` | `/api/admin/modules/{name}/parameters` | List declared parameters with their resolved values and control metadata |
| `GET` | `/api/admin/modules/{name}/model-options` | List the models a provider module offers, for a parameter that takes a model id; `?kind=` picks one kind of model |
| `PUT` | `/api/admin/modules/{name}/parameters/{parameterName}` | Save one tenant parameter value |
| `GET` / `PUT` | `/api/admin/modules/active-vector-store` | Read or select the tenant's active vector store |
| `GET` | `/api/admin/modules/backend-bindings` | List capability bindings and bindable modules |
| `PUT` | `/api/admin/modules/backend-bindings/{category}/{capability}` | Bind a capability to a wired module |

`GET /api/admin/modules` returns `[{ "name", "displayName", "category", "description", "requiredCategory", "isCore", "isEnabled", "updatedAt", "updatedBy" }]`; a module with no stored record is reported with the default enablement. `PUT /api/admin/modules/{name}` takes `{ "isEnabled": true }` and returns the same item. `404` when the module is not wired into the host; `409` when a core module (`isCore`) is disabled, or when enabling a module whose `requiredCategory` has no enabled module. When `IModuleActivationService` is registered the change runs its activation handlers.

`GET .../parameters` returns `{ "name", "displayName", "parameters": [ { "name", "displayName", "isRequired", "isSecret", "defaultValue", "value", "type", "allowedValues", "min", "max", "unit", "optionsSource", "allowCustomValue", "validationPattern", "formatHint", "typeInferred", ... } ] }`, where `value` is the effective host, tenant or default value and secrets are returned as `****`. The control metadata is additive: `type` is one of `string`, `secret`, `bool`, `int`, `decimal`, `enum`, `url` and `list` (a descriptor that declares none reports a type inferred from the secret flag and the default, `string` when unsure); `allowedValues` is `[ { "value", "label" } ]` for an `enum`; `min`, `max` and `unit` describe a number; `optionsSource` is `model-catalog` for a parameter whose choices are the provider's models, `allowCustomValue` says a value outside the choices is still accepted, and `validationPattern` (a regular expression) with `formatHint` describes the format such a value must have. See [Parameter types](../modules/index.md#parameter-types-and-the-configure-dialog). `PUT .../parameters/{parameterName}` takes `{ "value": "..." }` and answers `204`; a value that does not fit a type the descriptor declares (`typeInferred` is `false`: not a boolean, a number outside `min` and `max`, a value outside `allowedValues`, a malformed URL) answers `400` with `{ "message" }` and stores nothing, and an empty value always clears the setting. `404` for an unknown module or undeclared parameter, `409` when the parameter is read-only (every parameter of `storage-local`, `aws-s3`, `gcp-gcs` and `azure-blob`, which the operator sets in host configuration, as is `mongodb`'s) or pinned by host configuration, `501` when no `IModuleConfigStore` is registered. A secret parameter is encrypted when an `ISecretEncryptionService` is registered.

`GET .../model-options?kind=` returns `{ "module", "available", "kind", "source", "error", "models": [ { "id", "name", "description", "contextLength", "lifecycle", "deprecatedAt", "retiresAt", "kind" } ] }`. `kind` is one of the price catalog kinds (`chat`, `embedding`, `image`, `speech`, `transcription`, `video`, `avatar`, `music`, `voice`, `other`; any other value answers `400`). Without it a chat provider lists its chat models and a media module its own media models; the response `kind` is the filter you sent (`null` when none). A provider that offers several kinds (Gemini, Bedrock, OpenRouter, Pollinations) lists the asked kind from its own API; the media modules `openai-media`, `openai-speech`, `google-gemini-media` and `elevenlabs-media` read their provider's model list with the module's resolved configuration; a provider with no model API (fal, Runway, HeyGen, ComfyUI, MuseTalk, VoiceStudio, Vertex media) falls back to the price list by kind from the provider's model list, using the tenant's saved credentials. `source` is `catalog` for the live list and `price-list` when the live list could not be read and the provider's price list (the chat models its adapter knows) stands in; the same fallback fills `GET /api/admin/agent-providers` for a provider whose catalog is empty. A media module that is not enabled for the tenant reports `available: false` with an error category. It never fails because the list is missing: a module without a model list or a price list, or one whose credentials are not saved yet, answers `200` with `available: false`, an empty `models` and, when the call failed, only the error category. `404` for a module that is not wired.

`GET .../active-vector-store` returns `{ "active": "qdrant", "candidates": [ { "name", "displayName" } ] }` (wired `VectorStorage` modules). `PUT` takes `{ "moduleName": "qdrant" }` and must name a wired `VectorStorage` module.

`GET .../backend-bindings` returns `{ "bindings": [ { "category", "capability", "moduleName", "updatedAt" } ], "candidates": [ { "category", "name", "displayName" } ] }`. `PUT .../backend-bindings/{category}/{capability}` takes `{ "moduleName": "..." }` and answers `204`; the bindable categories are `VectorStorage` and `GraphStorage` (for example capability `retrieval` or `memory`). `400` for another category, a blank capability or module, or a module that is not wired in that category; `501` when no `ICapabilityBackendBindingStore` is registered.

---

## Admin — Storage Preferences (`/api/admin/storage/preferences`)

Per-usage overrides of which Storage module holds a tenant's objects (see [Storage](../storage/index.md)).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/storage/preferences` | List the tenant's overrides |
| `GET` | `/api/admin/storage/preferences/{usage}` | Read one override (`404` when none is set) |
| `PUT` | `/api/admin/storage/preferences/{usage}` | Set the provider for a usage |
| `DELETE` | `/api/admin/storage/preferences/{usage}` | Remove the override (`204`, or `404`) |
| `GET` | `/api/admin/storage/preferences/usages` | List the usages the host registers, for a picker; each configurable row carries a `layout` object |
| `GET` | `/api/admin/storage/preferences/layout` | Per object provider: effective base path, tenant-folder setting and state (`verified`, `marker`, `fresh`, `mismatch`, `unavailable`); read-only, never writes the marker |

`GET .../usages` returns `[ { "usage", "displayName", "description", "source", "writtenBy", "defaultBehavior", "configurable", "reason", "provider", "hasPreference", "deprecatedAlias" } ]` ordered by usage: every usage of the framework registry (`social-media`, `channel-media`, `channel-store`, `generated-media` and the local areas `agent-files`, `tool-output`, `cli-workspace`, `cli-sessions`), every usage with a host binding (`Modules:storage:Bindings:{usage}`), and every usage the caller's tenant has a preference for. `source` is `known`, `binding` or `preference` (the first that applies); `writtenBy` names the component that stores or reads it and `defaultBehavior` says where it goes with nothing configured; `configurable: false` marks a local area that cannot be bound to a provider (`reason` says why, `provider` is `null`, and `PUT` for it answers `400`); `provider` is otherwise the provider the host resolves without a tenant override (the binding, else `Modules:storage:DefaultProvider`, else `storage-local`); `hasPreference` says the tenant has stored an override; `deprecatedAlias` marks `channel-media`, the former name of `social-media`, which Channels adapters still use. Read-only, administrators only.

`PUT` takes `{ "providerName": "local" }`. The name must be a wired module of category `Storage` with a registered provider (`400` otherwise). A provider that is wired but disabled for the tenant is still accepted: the resolver, not this route, enforces enablement when the preference is used. Responses are `{ "tenantId", "usage", "providerName", "updatedAt", "updatedBy" }`.

---

## Admin — Pricing Overview and Overrides (`/api/admin/pricing`)

The single Pricing screen uses two routes. Reads need `lari.billing.manage`; the writes (`POST`, `PUT`, `DELETE`) also need the host-level permission `lari.tenants.manage` (`403` without it, on the older embedding route too), because an override changes the cost of every tenant. Prices are host-wide (no tenant claim is read for them).

| Method | Route | Purpose |
| --- | --- | --- |
| `GET` | `/api/admin/pricing/overview` | One row per model with a price anywhere, used by an agent of the caller's tenant or seen in the tenant's unpriced generation calls of the last 90 days (`unpricedGenerationCalls` on the row) |
| `GET` | `/api/admin/pricing/overrides` | List overrides |
| `GET` | `/api/admin/pricing/overrides/{id}` | Read one (`404` when absent) |
| `POST` | `/api/admin/pricing/overrides` | Create an override (`201`; `400` when invalid; `409` when the provider and model already have one) |
| `PUT` | `/api/admin/pricing/overrides/{id}` | Replace an override (`409` when another override has the provider and model) |
| `DELETE` | `/api/admin/pricing/overrides/{id}` | Revert the model to its table price (`204`, or `404`) |

**Overview.** `{ "overridesScope": "host", "catalog": { asOf, oldestAsOf, oldestAgeDays, staleAfterDays, isStale, disclaimer }, "units": [...], "kinds": [...], "unitsByKind": { "image": [...], ... }, "items": [...] }` (`unitsByKind` lists, per kind, the price units its cost formula reads; an override with any other unit, or a media list that mixes two billing bases, is rejected with `400`). Each item: `key` (`<provider>/<modelId>`), `provider`, `modelId`, `displayName`, `kind`, `currency`, `effective` and `table` (each `{ source, currency, prices, tiers }`, `prices` keyed by catalog unit such as `per_1m_input_tokens` or `per_image`; `table` is the price without an override, `null` when no table has one), `override` (`{ id, kind, note, updatedAt, updatedBy, currency, provider, modelName }` or `null`; `provider` and `modelName` are the identity the override is stored under, which an alias or vendor-prefixed sibling row that the override also prices shows too, so edit and revert use them, not the row's own), `isVerified`, `unverifiedReason`, `catalogEntry` (whether a catalog file lists the model), `asOf`, `ageDays`, `isStale`, `sourceUrl`, `usedByAgents` (agents of the caller's tenant) and `configKey` (the `Modules:<module>:Pricing:<model>` key of a Host config price). `source` is `override`, `host-config`, `provider`, `catalog` or `unknown`. `503` when the pricing service cannot report sources.

**Create or replace body.** `{ "provider", "modelName", "kind", "currency", "note", "prices": { "<unit>": number }, "tiers": [{ "minimumPromptTokens", "prices": { ... } }] }`. `kind` is a catalog kind (`chat`, `embedding`, `image`, `speech`, `transcription`, `video`, `avatar`, `music`, `voice`, `other`). Rules: `note` required (at most 500 characters); `currency` three letters (default `USD`); every unit must be a catalog unit (an unknown unit is a `400`, never dropped); prices non-negative, at most 10,000 per 1M tokens and 100,000 per other unit, at most six decimals; `chat` needs `per_1m_input_tokens` and `per_1m_output_tokens`, `embedding` only the input price, other kinds at least one price; tiers are chat-only, thresholds strictly increasing, each with input and output. Responses carry the stored override (`EmbeddingPricingOverride`: the fields above plus `id`, `pricePer1M`, `unitPrices`, `updatedAt`, `updatedBy`). Every change is written to the security audit (`PricingOverrideSet`, `PricingOverrideRemoved`). `503` problem JSON when the host registered no override store.

## Admin — Embedding Pricing Overrides (`/api/admin/embedding-pricing/overrides`)

Host-global price overrides for embedding models (`EmbeddingPricingOverride`; `lari.billing.manage`, and the writes need `lari.tenants.manage` too). Older route over the same store as [`/api/admin/pricing/overrides`](#admin--pricing-overview-and-overrides-apiadminpricing), kept for compatibility; an override created here is an embedding override and shows on the Pricing screen. Changes are audited too. They do not read a tenant claim, so every Administrator of the host sees the same list; changing it (`POST`, `PUT`, `DELETE`) needs the host-level permission `lari.tenants.manage`, as on the routes above. The rows layer over the built-in embedding price table and any live provider price (see [Billing and pricing](../core/billing-and-pricing.md#embedding-pricing)). Every route answers a `503` problem-details response when the host registered no `IEmbeddingPricingOverrideStore`; `AddLariCoreBillingServices` registers an in-memory store seeded from `EmbeddingPricing:Overrides`.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/embedding-pricing/overrides` | List overrides |
| `GET` | `/api/admin/embedding-pricing/overrides/{id}` | Read one (`404` when absent) |
| `POST` | `/api/admin/embedding-pricing/overrides` | Create an override (`201`; `400` when invalid; `409` for a duplicate) |
| `PUT` | `/api/admin/embedding-pricing/overrides/{id}` | Replace an override (`409` for a duplicate) |
| `DELETE` | `/api/admin/embedding-pricing/overrides/{id}` | Delete an override (`204`, or `404`) |

**Request body (`POST`, `PUT`):** `{ "provider": "openai", "modelName": "text-embedding-3-small", "pricePer1M": 0.02, "currency": "USD" }`. `provider` and `modelName` are required, `pricePer1M` must not be negative, and `currency` (at most 8 characters, default `USD`) is optional. A second override for the same provider and model (compared ignoring case and surrounding spaces) is a `409` `{ "message" }` on create or update. The stored override is returned with `id`, `provider`, `modelName`, `pricePer1M`, `currency`, `updatedAt` and `updatedBy`.

---

## Admin — Pricing Catalog (`/api/admin/pricing/catalog`)

Read-only, host-global view of the bundled catalog of public list prices (see [Billing and pricing](../core/billing-and-pricing.md#bundled-price-catalog)). It does not read a tenant claim.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/pricing/catalog` | Freshness: the newest and oldest `asOf`, the stale flag and one row per provider file |
| `GET` | `/api/admin/pricing/catalog/{provider}` | The entries of one provider file (a provider key or alias; `404` when unknown) |

The status response is `{ "asOf", "oldestAsOf", "oldestAgeDays", "staleAfterDays", "isStale", "disclaimer", "providers": [{ "provider", "asOf", "ageDays", "isStale", "entries", "verified", "unverified" }] }`. `asOf` is the newest provider date and `isStale` is true when the oldest provider file is older than `Lari:Billing:CatalogStaleAfterDays` (default 120). The provider response is `{ "provider", "asOf", "currency", "sources", "entries": [{ "id", "displayName", "kind", "status", "unverifiedReason", "free", "prices", "tiers", "variants", "sourceUrl", "asOf", "notes" }] }`; `prices` is keyed by unit (`per_1m_input_tokens`, `per_image`, ...) and is empty for an `unverified` entry. The prices are public list prices as of the stated date and may differ from an invoice.

### Effective prices (`/api/admin/pricing/effective`)

Read-only and host-global, administrators only. `GET /api/admin/pricing/effective` answers `{ "overridesScope": "host", "items": [{ "provider", "modelId", "source", "currency", "inputPer1M", "outputPer1M", "cacheReadPer1M", "cacheWritePer1M" }] }` with one item per `chat` and `embedding` entry of the catalog (verified or not), priced by the lookup a run uses for chat usage (`IPricingService`: the provider's own table, then the catalog); embedding models use it too, apart from the built-in embedding fallback table, which no catalog entry reaches. A provider is looked up by its catalog key, as the first-party pricing providers are named; a run that names its provider by a catalog alias (for example `amazon`) skips the provider table, which this screen does not reflect. The provider's table is read once per provider, so an unreachable provider costs one attempt per request. `source` is `override` (a price override, host-wide, there are no per-tenant price overrides: an embedding override from `/api/admin/embedding-pricing/overrides` or `EmbeddingPricing:Overrides` sets only `inputPer1M`, while a chat override made on the Pricing screen (`/api/admin/pricing/overrides`) surfaces as `override` too, with all the prices of that override), `provider` (the provider's own table, which includes the `Modules:<module>:Pricing` rows and live data; the two are not told apart), `catalog` (the bundled catalog) or `unknown` (no price; the amounts are `null`, never zero). Asking the provider tables can trigger their cached live price fetch. The response is `503` when the registered `IPricingService` does not implement `IPricingSourceService`.

---

## Admin — Skills (`/api/admin/skills`)

Tenant skill catalog; see the [Skills guide](../skills/index.md) for the model, bindings and runtime activation.

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/skills?ownerModule={name}` | List the effective shared and tenant skills; the filter is optional |
| `GET` | `/api/admin/skills/{key}` | Read one skill |
| `POST` | `/api/admin/skills` | Create a tenant skill |
| `PUT` | `/api/admin/skills/{key}` | Replace a tenant skill and increment its version |
| `DELETE` | `/api/admin/skills/{key}` | Delete a tenant skill |
| `GET` | `/api/admin/skills/{key}/export` | Download one skill as `{key}.md` (`text/markdown`) |
| `POST` | `/api/admin/skills/import` | Import `SKILL.md` files (`multipart/form-data`, repeated `files`) |

**Create/update request body:**
```json
{
  "key": "research.summary",
  "displayName": "Research summary",
  "description": "Summarise evidence with sources.",
  "instructions": "Use only retrieved evidence...",
  "allowedTools": ["search_knowledge_base"],
  "ownerModule": null,
  "tags": ["research"],
  "isEnabled": true
}
```

Keys are normalized (trimmed, lower-case) and validated by `SkillValidation`; a key that already exists in the tenant is a `409` on create, an unknown key a `404` on update, and a validation failure a `400`. Responses carry `key`, `displayName`, `description`, `instructions`, `allowedTools`, `ownerModule`, `tags`, `isEnabled`, `version`, `tenantId`, `sourceFormat`, `createdAt`, `updatedAt`, `updatedBy` and `isShared`.

`POST /api/admin/skills/import` processes each file on its own and answers `200` with one result per file: `{ "fileName", "success": true, "key", "warnings" }`, or `{ "fileName", "success": false, "error" }` for a file that exceeds the size limit (`SkillValidation.MaxInstructionsCharacters` plus 16 KiB) or fails to parse. An existing skill with the same key in the tenant is updated and its version incremented.

---

## Admin — Tenants (`/api/admin/tenants`)

Tenant catalog and cross-tenant access. Every route uses the `TenantCatalogManage` authorization policy (core permission `lari.tenants.manage`) (a host-level grant on the membership that no access profile carries), and the security audit trail records the changes (`TenantCreated`, `TenantModeChanged`, `TenantAccessChanged`, ...).

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/tenants` | List tenants with the tenant mode, first tenant and the user count of each tenant |
| `GET` | `/api/admin/tenants/{tenantId}` | One tenant with its `userCount` (`404` for an unknown or deleted tenant) |
| `PUT` | `/api/admin/tenants/mode` | Switch between `SingleTenant` and `MultiTenant` |
| `POST` | `/api/admin/tenants` | Create a tenant |
| `PUT` | `/api/admin/tenants/{tenantId}` | Rename, suspend or reactivate a tenant |
| `DELETE` | `/api/admin/tenants/{tenantId}` | Soft-delete a tenant |
| `GET` | `/api/admin/tenants/{tenantId}/access` | List the caller's tenant users and whether each has access to the target tenant |
| `PUT` | `/api/admin/tenants/{tenantId}/access/{userId}` | Grant, change or revoke a user's access |

`GET` returns `{ "tenantMode": "SingleTenant", "firstTenantId": "default", "tenants": [ { "id", "displayName", "status", "isFirst", "createdAt", "updatedAt", "userCount" } ] }` (deleted tenants are omitted). `userCount` is the number of **active members** of the tenant (memberships with `isActive`; a suspended tenant keeps its count, an inactive membership is not counted). The list gets all counts with one grouped query on the membership store (`ITenantMembershipStore.CountByTenantsAsync`: an aggregation in MongoDB, `GROUP BY` in PostgreSQL, the tenant index in Redis, a pass over the dictionary in memory) instead of loading every membership; `GET .../{tenantId}` and the answers of `POST` and `PUT .../{tenantId}` carry the same field (`CountByTenantAsync`). The count only reads memberships of the requested tenants, so tenant isolation and the `TenantCatalogManage` policy are unchanged. `PUT .../mode` takes `{ "tenantMode": "MultiTenant" }` and answers the stored mode name; `400` for another value, `409` until the first tenant exists or when the global settings changed concurrently.

`POST` takes `{ "tenantId": "acme", "displayName": "Acme" }`, normalizes the id and answers `201` with the tenant plus `signInAvailable` and `note`; the creator is provisioned with access when possible. **Creating a tenant is allowed in either mode, on purpose:** a host starts single-tenant, the administrator prepares the other tenants and then switches the mode (`PUT .../mode`), which is also how the samples work. While the mode is `SingleTenant`, only the first tenant accepts sign-in (any other tenant id answers `401` `Invalid tenant.`), so the answer carries `"signInAvailable": false` and a `note` that says to switch the mode first; with `MultiTenant` (or for the first tenant) `signInAvailable` is `true` and `note` is null. The Tenants screen shows the same explanation. `400` for a missing id or invalid values and `409` when the tenant exists or the catalog is inconsistent. `PUT .../{tenantId}` takes `{ "displayName": "...", "status": "Active" }` (`Active` or `Suspended`); deleting through `status` is a `400` and `DELETE` is the way to remove a tenant. Store rules protect the first tenant (`409`, the same on the in-memory, MongoDB and PostgreSQL stores): it can be renamed, but suspending it (any status other than `Active`) or deleting it is refused, because every sign-in of a single-tenant host goes through it and the host would lock everybody out. The controller adds the same `409` for an administrator who suspends or deletes the tenant they are currently signed in to (switch to another tenant first); `message` says which rule applies.

`GET .../access` lists the users of the caller's own tenant (from the tenant claim) and reports, per user, their membership in the target tenant: `{ "tenantId", "tenantDisplayName", "users": [ { "userId", "email", "userName", "displayName", "profileIds", "profiles", "roles", "permissions", "isActive", "hasAccess" } ] }`. `PUT .../access/{userId}` takes `{ "profileIds": [...], "permissions": [...], "isActive": true }` and answers the updated user (`TenantUserAccessResponse`: `profileIds`, `profiles`, effective `roles` and `permissions`). The profile ids resolve in the **target** tenant. `permissions` accepts only the host-level ids (`lari.tenants.manage`, `lari.platform.view`) and the caller must hold each one it adds (`403 grant_not_allowed`); a tenant-level id is `400 use_access_profiles`. The same rules as `PUT /api/admin/users/{userId}` apply to the profiles (`grant_not_allowed`, `unknown_profile`, `too_many_profiles`, `last_administrator`); the type is closed (`roles` is a `400`); `404` for an unknown or deleted target tenant, or for a `userId` that is not a user of the caller's tenant. `profileIds` and `isActive` are required here too (`400 required_field`), `version` works as on `PUT /api/admin/users/{userId}` (`409 version_conflict`), and the target checks of that route apply (`403 profile_more_powerful`). Both routes answer `401` when the caller has no tenant claim, and so do the access-profile routes (`/api/admin/access-profiles`, `/api/admin/permissions`) instead of falling back to a default tenant; the target tenant itself need not match the claim, which is how an administrator grants a user access to another tenant.

---

## SignalR Hub (`/hubs/lari/runs`)

The `AgentRunHub` provides real-time run event streaming and control.

**Connection:** `http://localhost:8080/hubs/lari/runs`

**Authentication:** the hub is `[Authorize]`. Browsers send the bearer token as the `access_token` query parameter, which `LariBearerAuthenticationHandler` accepts only for paths starting with `/hubs/lari/runs`; non-browser clients can use the `Authorization` header or an access token provider. The route is mapped by `MapLariRunHub(pattern)`, so the pattern is the host's choice (the query-token rule is tied to the default path).

### Client Methods

| Method | Parameters | Description |
| --- | --- | --- |
| `SubscribeRun` | `runId: Guid`, `afterSequence?: long` | Subscribe to a run's events. Optionally replay from a specific sequence (for reconnection). |
| `ApproveTool` | `runId: string`, `toolCallId: string` | Approve a pending tool call, record the decision in the audit trail and start the continuation. A `Privileged` call needs `lari.tools.privileged`. |
| `RejectTool` | `runId: string`, `toolCallId: string`, `reason?: string` | Reject a pending tool call and start the continuation |
| `ResumeRun` | `runId: string` | Resume a run that is waiting for approval (error when the run is in another state) |

Hook events (`HookStarted`, `HookCompleted`, `HookFailed`) are published on the same stream as any other run event.

`SubscribeRun` first replays the run's stored history from `IAgentRunEventStore` (events after `afterSequence`), then follows the live `IRunEventBus` until the run reaches a terminal state or the connection closes; a run that is already terminal returns after the replay. Methods throw `HubException` (`Run not found or access denied.`, `A valid run id and tool call id are required.`) on invalid input.

### Server Events

| Event | Payload | Description |
| --- | --- | --- |
| `OnEvent` | `AgentRunEvent` | Fired for each run event (history replay and live tail alike) |

A decision taken with `ApproveTool` or `RejectTool` (or the REST approval routes) is the run event `ApprovalDecided` on that same `OnEvent` call and in the run history: `data` is `{ toolCallId, decision, decidedBy, reason }` with `decision` = `approved` or `rejected` (`reason` only for a rejection). It is numbered like any other event of the run, so it reaches subscribers connected to any replica and a reconnect with `afterSequence` replays it. There is no other server message: the former `OnStatusChanged` group message, which only reached the connections of one process, was removed.

### Transport

The browser client connects with WebSockets only: `skipNegotiation: true` and `transport: signalR.HttpTransportType.WebSockets`. A SignalR connection token is valid only on the pod that issued it, so a `negotiate` request and the WebSocket upgrade could land on two replicas; skipping the negotiation removes the problem without session affinity. Long polling and server-sent events are not used; an ingress or proxy in front of the API must allow WebSocket upgrades (`Upgrade` and `Connection` headers) on `/hubs/lari/runs`. The bearer token travels in the `access_token` query value on that path.

### Access Control

- Subscribe/approve/reject/resume require the caller to be in the same tenant as the run.
- Unassigned runs (empty `UserId`) require `lari.runs.manage_all` to act on.
- The run owner or a holder of `lari.runs.manage_all` may approve, reject, resume or subscribe. A missing run, another tenant's run and another user's run are all reported as `Run not found or access denied.`

### Reconnection

The client can pass `afterSequence` to `SubscribeRun` to replay events from a specific point. Replay is read from the durable event store, so it works even after the live `IRunEventBus` dropped its own history (the in-memory bus keeps a finished run's history for 10 minutes, `InMemoryRunEventBus.DefaultCompletedRunRetention`). Subscribing by a nested delegated run's own id replays and follows the root run's stream (history and live tail share one id and one sequence space, so `afterSequence` is a root-stream sequence) and forwards only the events of that run: those projected from it (`sourceRunId` equal to the id) or published by it. The root's own events, sibling runs and deeper descendants are dropped in the replay and in the tail, and the subscription ends when the run is terminal at subscribe time, when its terminal event is seen, when a later non-delta event of the root shows the run has finished (a child's terminal event is never projected onto the root stream), or when the root stream completes (`AgentRunHub.SubscribeRun`). Subscribing by a root run id is unchanged. The REST equivalent is [`GET /api/lari/runs/{runId}/events`](#get-apilarirunsrunidevents).
