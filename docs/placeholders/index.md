← [Documentation home](../README.md)

# Placeholders

![Placeholders page with the runtime catalog and the list of the tenant's custom placeholders](../screenshots/ui/70-placeholders-catalog.png)

*The placeholders admin screen. See the [screenshot gallery](../frontend/screenshots.md#70-placeholders).*

Lari.AI supports `${{name}}` variable substitution in text surfaces. Placeholders are resolved at runtime, allowing dynamic content injection without recompiling the host.

This page is the complete reference for the placeholder system: surfaces, reserved names, sources, trust boundary, validation and the admin API. [Hooks & Placeholders](../runtime/hooks-and-placeholders.md) covers only the hook engine, and [Core: Tools, Hooks & Placeholders](../core/tools-hooks-placeholders.md#placeholders) covers only the `PlaceholderDefinition` domain type.

## Substitution Surfaces

The agent loop substitutes placeholders in three locations:

1. **System prompt** — substituted before the first model call for each run.
2. **User input** — substituted before context assembly.
3. **Tool invocation results** — substituted after tool execution, before the result is sent to the model.

The runtime also substitutes operator-owned integration templates: managed API
tool endpoints, headers, and bodies, plus MCP command, argument, working
directory, and environment settings. These templates use the operator trust
level described below.

Resolution results are cached in each `PlaceholderResolutionContext`. The
agent run reuses separate operator and untrusted contexts; managed integration
calls create their own context for each invocation.

## Reserved System Placeholders

These names are resolved from the run context automatically and cannot be overridden by administrators:

| Placeholder | Value | Example |
| --- | --- | --- |
| `userId` | Authenticated user ID | `usr_019fa...` |
| `sessionId` | Current chat session ID | `019fb...` |
| `tenantId` | Current tenant ID | `default` |
| `runId` | Current run ID | `019fc...` |
| `agentId` | Agent definition ID | `019fa...` |
| `agentName` | Agent definition name | `assistant` |
| `approvalGranted` | `true` when the current tool call was approved by a person, otherwise `false` | `true` |
| `date` | Current date in the tenant's time zone (UTC when the tenant has none) | `2026-07-27` |
| `time` | Current time of day in the tenant's time zone; it changes every second, so a system prompt that uses it never matches the prompt cache | `17:30:00` |
| `timeHour` | Current hour in the tenant's time zone, as `HH:00`; it changes once an hour, so a system prompt that uses it keeps its prompt cache for that long | `17:00` |
| `utcNow` | Current UTC timestamp | `2026-07-27T17:30:00Z` |

Reserved names are listed by `PlaceholderValidation.ReservedSystemNames` and exposed via `GET /api/admin/placeholders/reserved-names`.
Validation also blocks names beginning with `defaultAgent.`, although that
prefix is not enumerated by the reserved-names endpoint; the runtime catalog
shows the registered `defaultAgent.*` providers separately.
`approvalGranted` is a read-only boolean taken from the run context; untrusted text can read it. Because it is
reserved, saving a configured placeholder with this name (any casing) is rejected with `400`. Rows saved under that
name before this check existed are not migrated and stay unused, because system names resolve first. The managed
integration validation reads the same `ReservedSystemNames` set, so the catalog, the reserved names, the runtime
resolver and the integration validation cannot drift apart (a test enforces it).

**Time and the prompt cache.** `time` and `utcNow` change on every call, so a system prompt that uses them is never read from the provider's prompt cache. Prefer `date` or `timeHour`, or leave the prompt without a time and set the agent's **time context** (`AgentDefinition.TimeContext`: `None`, the default, `Date` or `DateTime`; `timeContext` in the agent API). The runtime then adds a system-supplied context message with the date (and time) of the tenant's time zone before the user message of each turn, stores it with the turn so later requests resend the same bytes, and hides it from the conversation the person sees. Compaction drops it like a recalled-memory block.

## Trust boundary

`PlaceholderResolutionContext.Trust` identifies who authored the text being
expanded:

| Text source | Trust | What expands |
| --- | --- | --- |
| Agent system prompt and operator-configured integration/API templates | `OperatorTemplate` | System/runtime values, configured placeholders, `prompt:`, `secret:`, `module:`, and fixed, environment, or tool-result sources. |
| End-user input and tool/fetched content | `Untrusted` | Run-context values only. Configured placeholders, prompt references, secrets, module settings, and tool-backed lookups remain literal. |

This prevents a user message, web page, or tool result from triggering a secret
lookup or a tool invocation through placeholder syntax. Unresolved placeholders
remain unchanged in the text.

## Configuration Sources

Each placeholder has a `PlaceholderSourceKind` that determines how its value is resolved:

### Fixed

Returns the configured `Value` directly. Useful for static configuration like company name, environment labels, or API base URLs.

```json
{
  "name": "company-name",
  "source": "Fixed",
  "value": "Acme Corp"
}
```

### EnvironmentVariable

Reads from the host environment using `Value` as the variable name. Falls back to `DefaultValue` if the variable is not set, and also when its name suggests a secret (it contains `KEY`, `SECRET`, `PASSWORD`, `PWD`, `TOKEN`, `CREDENTIAL`, `CONNECTIONSTRING`, `CONN_STRING`, `CERT`, `PRIVATE` or `AUTH`): placeholders are written by tenant administrators and the environment belongs to the host.

```json
{
  "name": "api-base-url",
  "source": "EnvironmentVariable",
  "value": "API_BASE_URL",
  "defaultValue": "https://api.example.com"
}
```

### ToolResult

Invokes the tool named in `ToolName` with `ToolArguments` (JSON) and uses the response as the value. The call goes through the normal tool-call pipeline and runs only when it is explicitly `ReadOnly` and requires no approval. Refusal, error, or exception returns `DefaultValue`; a successful empty response remains empty.

```json
{
  "name": "current-timezone",
  "source": "ToolResult",
  "toolName": "get_timezone",
  "toolArguments": "{\"location\": \"São Paulo\"}",
  "defaultValue": "UTC"
}
```

### Prompt composition

See the [Prompt catalog guide](../prompts/index.md) for ownership,
administration, registration, and persistence details.

Reusable prompt definitions are addressed through the `prompt:` namespace:

```text
${{prompt:research.operating-principles}}
```

Prompt content is expanded before the model call and may reference another
prompt or any existing placeholder. Expansion is cached per run and limited to
eight nested levels. Missing prompts remain unresolved; cycles and depth
overflow fail the run with a `PromptExpansionException`. See the [API
reference](../api/index.md) for the host endpoints and the [core contracts](../core/index.md)
for the placeholder and prompt types.

Prompt references expand only in operator-authored text. In untrusted user or
tool text, `${{prompt:key}}` stays literal.

## Secret and module namespaces

Operator-authored templates may use `${{secret:key}}` to read and decrypt a
tenant secret, and `${{module:module-id.parameter-name}}` to read tenant module
configuration. Secret expansion requires both an `ISecretStore` and an
`ISecretEncryptionService`; a missing secret or decryption failure leaves the
placeholder unresolved. A missing or empty module setting also remains literal, and so does a module parameter marked secret (an API key): no placeholder reads it.
These namespaces are resolved by the runtime and are not editable
`PlaceholderDefinition` sources.

## Tenant-Scoped Overrides

Placeholders can be global (empty `TenantId`) or tenant-scoped. When a tenant defines a placeholder with the same name as a global one, the tenant-scoped version takes precedence for that tenant's runs.

- **Global definitions** are code-seeded or set with `TenantId = ""`.
- **Tenant definitions** are created via the admin API with the authenticated tenant's ID.
- **Resolution order:** Tenant-scoped first, then global, then `DefaultValue`.

## Validation Rules

Shared validation is enforced by `PlaceholderValidation` in `Lari.AI.Core`:

- Reserved system names (including `approvalGranted`) and the `defaultAgent.*` namespace cannot be used for configured placeholders; the admin API answers `400` with the reserved-name message.
- `Name` is required and trimmed.
- For `ToolResult` source: `ToolName` is required.
- For `EnvironmentVariable` source: `Value` (the env var name) is required.
- Names are unique within a tenant (case-insensitive).

## Admin API

| Method | Endpoint | Description |
| --- | --- | --- |
| `GET` | `/api/admin/placeholders` | List tenant placeholders |
| `GET` | `/api/admin/placeholders/catalog` | List tenant, system, and module runtime placeholders |
| `GET` | `/api/admin/placeholders/reserved-names` | List reserved system names |
| `POST` | `/api/admin/placeholders` | Create placeholder |
| `PUT` | `/api/admin/placeholders/{name}` | Update placeholder |
| `DELETE` | `/api/admin/placeholders/{name}` | Delete placeholder |

All endpoints require the **Administrator** role.

### Create Placeholder

```http
POST /api/admin/placeholders
Content-Type: application/json

{
  "name": "project-name",
  "description": "The current project name",
  "source": "Fixed",
  "value": "LARI Framework",
  "toolName": null,
  "toolArguments": null,
  "defaultValue": null
}
```

### Response

```json
{
  "name": "project-name",
  "description": "The current project name",
  "source": "Fixed",
  "value": "LARI Framework",
  "toolName": null,
  "toolArguments": null,
  "defaultValue": null,
  "tenantId": "default",
  "isShared": false
}
```

## Runtime catalog and React Admin UI

The `IRuntimePlaceholderProvider` contract includes optional read-only
descriptors. Runtime modules use these descriptors to publish the names they
actually register, together with a description and owning module. The admin
catalog combines those descriptors with the reserved system placeholders and
the tenant registry without exposing resolved values. The response is exposed
by `GET /api/admin/placeholders/catalog`:

- `registered`: tenant/global definitions, which retain the existing CRUD
  behavior;
- `system`: context placeholders such as `${{userId}}` and `${{tenantId}}`;
- `runtime`: placeholders published by `IRuntimePlaceholderProvider`
  implementations, such as `${{agent.skillIndex}}`
  (`AgentSkillIndexPlaceholderProvider`) and the `${{defaultAgent.*}}` names
  (`DefaultAgentRoutingPlaceholderProvider`, registered by
  `AddLariAgentOrchestration()`). A host or module can register more.

The React administration console displays `system` and `runtime` entries in a
read-only runtime catalog and keeps `registered` entries in the editable
tenant configuration table.

## Persistence

| Store | Implementation | Notes |
| --- | --- | --- |
| In-memory | `InMemoryPlaceholderRegistry` | Default, ephemeral |
| MongoDB | `MongoPlaceholderRegistry` | Unique `(TenantId, Name)` index on `placeholders` collection |
| PostgreSQL | `PostgresPlaceholderRegistry` | Registered by the PostgreSQL persistence package |

## Usage Examples

In an agent's system prompt:

```
You work for ${{company-name}}. The current project is ${{project-name}}.
The user's ID is ${{userId}} and they are in tenant ${{tenantId}}.
Current UTC time: ${{utcNow}}.
```

In tool results, a `${{current-timezone}}` placeholder resolved via a tool call would be substituted before the model sees the result.
