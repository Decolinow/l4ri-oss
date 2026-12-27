← [Documentation home](../README.md)

# Prompt catalog

The prompt catalog stores reusable, versioned text templates for agents and
operator-configured integrations. A prompt contains content and metadata; it
does not grant tools or permissions. The Core contract is
[`PromptDefinition`](../../Lari/Lari.AI.Core/Prompts/Domain/PromptDefinition.cs)
and [`IPromptCatalog`](../../Lari/Lari.AI.Core/Prompts/Ports/IPromptCatalog.cs).

## Composition at runtime

In operator-authored text, reference a prompt by key:

```text
${{prompt:prompts.evidence-grounding}}
```

The placeholder resolver loads the enabled prompt for the current tenant, then
recursively expands placeholders in its content. A prompt may include another
`prompt:` reference or other supported operator placeholders. Untrusted user
input and tool output do not expand prompt references; see the [placeholder
trust boundary](../placeholders/index.md#trust-boundary).

Missing or disabled prompts remain as literal `${{prompt:key}}` text. A cycle or
more than eight nested expansions raises `PromptExpansionException` from the
substitution call. In the agent system prompt path this fails run setup; in an
integration template it fails that invocation.

## Tenant ownership and versions

An empty `TenantId` marks a shared prompt visible to all tenants. A tenant
prompt with the same key takes precedence for that tenant. The catalog list
can be filtered by `OwnerModule`.

The admin API creates and updates tenant-owned prompts. `POST` creates version
1 and may create a tenant override for a shared key. `PUT` updates a
tenant-owned prompt and increments its version; it does not edit a shared
definition directly. `DELETE` removes only the tenant-owned entry, so a shared
prompt with the same key becomes visible again.

## Administration API

The opt-in web integration exposes these tenant-scoped routes to users with the
`lari.agents.manage` permission:

| Method | Route | Behavior |
| --- | --- | --- |
| `GET` | `/api/admin/prompts?ownerModule={name}` | Lists shared and tenant prompts visible to the caller; the filter is optional. |
| `GET` | `/api/admin/prompts/{key}` | Reads one tenant-visible prompt. |
| `POST` | `/api/admin/prompts` | Creates a tenant prompt. |
| `PUT` | `/api/admin/prompts/{key}` | Updates a tenant-owned prompt. |
| `DELETE` | `/api/admin/prompts/{key}` | Removes a tenant-owned prompt. |

Create/update JSON uses `key`, `displayName`, `description`, `content`,
`ownerModule`, `tags`, and `isEnabled`. Keys are normalized to lowercase and
must match `^[a-z0-9]+(?:[._-][a-z0-9]+)*$`. Content is required and limited to
64,000 characters. The key is limited to 128 characters, the display name to 200, the description to 1,000, and a prompt has at most 32 tags of at most
64 characters each. The `ownerModule` defaults to `prompts`; versions must be
positive.

An update may send `expectedVersion`, the version the editor read. When the stored version is different, the update is refused with `409`
(`{ message, currentVersion }`) and nothing is written, so two people editing the same prompt cannot silently overwrite each other; read it
again and apply the change to the current text. Omit the field to skip the check. See
[`PromptsAdminController`](../../Lari/Lari.AI.Extensions.Web/Controllers/PromptsAdminController.cs)
and [`PromptValidation`](../../Lari/Lari.AI.Core/Prompts/Domain/PromptValidation.cs).

## Module seeds

`services.AddPrompts()` registers the `prompts` module, a catalog fallback, and
an activation handler. When the module is enabled for a tenant, the handler
adds these templates only when catalog lookup returns no prompt for the key;
an existing disabled prompt also counts as present and is not re-enabled or
overwritten:

| Key | Purpose |
| --- | --- |
| `prompts.no-invention` | Avoids unsupported claims and makes evidence gaps explicit. |
| `prompts.evidence-grounding` | Composes `prompts.no-invention` with evidence guidance. |
| `prompts.clarify-missing-context` | Requests concise clarification before consequential action when required context is unavailable. |
| `prompts.concise-business-output` | Provides a reusable format for concise operational answers. |

The seed definitions are in
[`PromptModuleSeeds`](../../Lari/Lari.AI.Runtime/Prompts/Application/PromptModuleSeeds.cs);
the activation handler leaves customized prompts intact.

## Registration and persistence

```csharp
services.AddPrompts();
services.AddLariCoreAgentSupportServices();
```

`AddLariCoreAgentSupportServices` creates the default placeholder substitution
service with `IPromptCatalog`. The host must also register the placeholder
registry, secret store, and secret encryption service required by that
extension. An existing placeholder service can be supplied by the host.

| Catalog | Registration | Durability |
| --- | --- | --- |
| In-memory | `AddPrompts()` when no catalog adapter exists | Process-local; lost on restart. |
| MongoDB | `AddLariMongoPersistence(...)` before `AddPrompts()` | Persistent `prompts` collection with a unique `(TenantId, Key)` index (`MongoPromptCatalog`). |
| PostgreSQL | `AddLariPostgresPersistence(...)` before `AddPrompts()` | `PostgresPromptCatalog`. |

See [Persistence](../persistence/index.md) and
[DI registration](../runtime/di-and-tool-discovery.md) for host composition.

## Verification coverage

Source tests cover prompt validation and catalog behavior in
`Lari.AI.Core.Tests` and `Lari.AI.Runtime.Tests`; placeholder expansion tests
cover nested references, missing keys, cycles, and trust behavior. No test
names the disabled-prompt case or the eight-level depth limit
(`PromptValidation.MaxExpansionDepth`) explicitly. These are source coverage
references, not a statement that the suites were run for this page.
