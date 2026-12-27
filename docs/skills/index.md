← [Documentation home](../README.md)

# Skills

![Skills catalog with the built-in skills and a tenant skill](../screenshots/ui/37-skills-catalog.png)

*The skills admin screen. See the [screenshot gallery](../frontend/screenshots.md#37-skills).*

Skills are tenant-aware, reusable instructions that an agent can load only when
they apply. A skill has a short description, a Markdown instruction body, and
an optional list of tool names. The Core contracts are
[`SkillDefinition`](../../Lari/Lari.AI.Core/Skills/Domain/SkillDefinition.cs),
[`AgentSkillBinding`](../../Lari/Lari.AI.Core/Agents/Domain/AgentSkillBinding.cs),
and [`ISkillCatalog`](../../Lari/Lari.AI.Core/Skills/Ports/ISkillCatalog.cs).

## Progressive disclosure

The runtime keeps full skill instructions out of the initial model context.
Instead, a prompt can include `${{agent.skillIndex}}` to show the enabled
skills bound to the current agent as key/description lines. This placeholder
does not include instruction bodies. The built-in DefaultAgent prompt includes
it and binds six shared skills.

When an agent has skill bindings, the runtime can expose two tools:

1. `search_skills` searches the agent's enabled bindings. It compares query
   terms case-insensitively against the key, display name, description, and
   tags, then returns at most five key/description matches. This is text
   overlap, not embedding-based search.
2. `read_skill` checks that the requested skill is enabled and bound to the
   agent, records it as activated for the current run and, when the run belongs
   to a chat session, for the whole conversation, and returns its full
   instructions. Above the per-conversation limit (`RuntimeLimits.MaxActiveSkillsPerConversation`, default 8) it returns a refusal and activates nothing.
3. On the next model turn, and on every later run of the same session, the runtime adds the activated skill's
   `AllowedTools` to the candidate tool names. If the binding has a non-empty
   `ToolOverride`, only the intersection is considered. The normal registry,
   module, exposure, role, permission, approval, and risk checks still apply;
   a skill cannot grant access that the caller does not already have.

A binding can also be **pre-activated** (`AgentSkillBinding.PreActivated`): the skill is then active from the first turn of every run
of the agent, with no `read_skill` round. Its instructions are added to the system prompt, its tools are offered from the start, and
`${{agent.skillIndex}}` no longer lists it. Use it for the one or two skills an agent needs on almost every turn: the instructions cost
their tokens on every model call, so keep the others on demand.
The agent administration API reads and sets it as `skillBindings[].preActivated`.

An agent binding can be disabled without deleting the catalog entry. A skill
must also be enabled. Bindings are managed through the agent administration
API; an update that omits `skillBindings` preserves them, while an empty list
clears them. See the [host endpoint reference](../web/host-api.md#endpoint-contract)
for route access rules and
[`SkillTools`](../../Lari/Lari.AI.Runtime/Tools/BuiltIn/SkillTools.cs) for the
runtime checks.

The activation lives for the **whole conversation**: the next turn of the same session starts with the skill's tools already offered, revalidated against the current binding, skill version and permissions, with a cap on active skills per conversation. The tools it adds are appended at the end of the tool list. The design is in [Skills stay active for the whole conversation](conversation-activation.md); what it does to the provider's prompt cache, and how it is measured, is on [Skills and the prompt cache](prompt-caching.md).

## Shared and tenant skills

The runtime's built-in catalog supplies these shared definitions:

| Key | Purpose |
| --- | --- |
| `core.knowledge-research` | Search approved shared knowledge and report evidence gaps. |
| `core.user-memory` | Recall and save stable user context under the memory policy. |
| `core.workspace-inspection` | Inspect authorized workspace files with bounded reads. |
| `core.workspace-editing` | Make explicitly requested workspace edits through authorized tools. |
| `core.time-and-utility` | Use time and utility tools only when the task needs them. |
| `core.web-research` | Retrieve a specific web page when requested. |
| `core.runtime-diagnostics` | Restricted administrative diagnostics. This is not bound to the default DefaultAgent. |

The tenant can store a skill with the same key to override a shared definition
for that tenant. The DefaultAgent binds the first six skills above; it does not
bind `core.runtime-diagnostics`. See
[`BuiltInSkillDefinitions`](../../Lari/Lari.AI.Runtime/Skills/Application/BuiltInSkillDefinitions.cs)
and [`DefaultAgentDefinitionFactory`](../../Lari/Lari.AI.Runtime/Agents/Application/DefaultAgentDefinitionFactory.cs).

## Administration API

The opt-in web integration exposes these tenant-scoped routes to users with the
`lari.agents.manage` permission:

| Method | Route | Behavior |
| --- | --- | --- |
| `GET` | `/api/admin/skills?ownerModule={name}` | Lists tenant-visible shared and tenant skills; `ownerModule` is optional. |
| `GET` | `/api/admin/skills/{key}` | Reads one tenant-visible skill. |
| `POST` | `/api/admin/skills` | Creates a tenant skill. A tenant can use a shared skill's key as an override. |
| `PUT` | `/api/admin/skills/{key}` | Updates an existing tenant-owned skill and increments its version. |
| `DELETE` | `/api/admin/skills/{key}` | Removes the tenant-owned entry. If it overrode a shared skill, the shared skill becomes visible again. |
| `GET` | `/api/admin/skills/{key}/export` | Downloads one skill as `SKILL.md`. |
| `POST` | `/api/admin/skills/import` | Imports multiple `SKILL.md` files and returns a result for each file. |

Create and update JSON uses `key`, `displayName`, `description`, `instructions`,
`allowedTools`, `ownerModule`, `tags`, and `isEnabled`. Keys are normalized to
lowercase and must match `^[a-z0-9]+(?:[._-][a-z0-9]+)*$`. Descriptions are
required and limited to 400 characters; instructions are required and limited
to 64,000 characters. The key is limited to 128 characters, the display name to 200, a skill has at most 32 tags of at most 64 characters and
grants at most 64 tools of at most 200 characters. Tags and the display name are matched by `search_skills` like the key (without regard to accents), so a
skill written in English is found in Portuguese by giving it a Portuguese display name and Portuguese tags as synonyms. An update may send
`expectedVersion`, the version the editor read; when the stored version differs the update is refused with `409`
(`{ message, currentVersion }`) and nothing is written. `ownerModule` defaults to `skills` when omitted. The
controller assigns version 1 on create and increments the current version on
update; Core validation rejects a non-positive version. The Core validator
rejects blank allowed-tool names, but the admin controller trims and removes
blank entries before validating a request, so an API request containing one
does not fail for that reason. See
[`SkillsAdminController`](../../Lari/Lari.AI.Extensions.Web/Controllers/SkillsAdminController.cs)
and [`SkillValidation`](../../Lari/Lari.AI.Core/Skills/Domain/SkillValidation.cs).

## `SKILL.md` import and export

The built-in codec handles a deliberately small frontmatter subset rather than
general YAML. The required fields are `name` and `description`; it also reads
`display-name`, `allowed-tools`, `tags`, and `version`. Unknown frontmatter keys
are ignored with warnings. The body after the closing `---` delimiter is kept
as Markdown instructions.

Import processes each file independently. Each file is limited to 80,384
bytes. A malformed or invalid file receives an error in its own result and
does not prevent other files from being processed. Importing a key already
owned by the tenant replaces it and increments its version; a new key starts
at version 1. The importer assigns the current tenant and marks the source as
`ImportedMarkdown`.

Export includes the key, display name, description, allowed tools, tags,
version, and instruction body. It does not serialize every catalog property:
tenant ownership, `OwnerModule`, enabled state, and audit timestamps are not
part of this file format. Importing an export therefore preserves its
instruction content and supported frontmatter, not the entire catalog record.

## Registration and persistence

```csharp
services.AddSkills();
```

`AddSkills` registers the `skills` module descriptor, the Markdown codec, an
in-memory catalog when no catalog adapter is registered, and an in-memory
per-run activation store when no activation adapter exists. The conversation-level activation needs no registration: it is stored on the chat session by the registered `IChatSessionStore`. Built-in shared
definitions are overlaid on a registered catalog, so persistence adapters
still expose the defaults unless a stored definition overrides the same key.

The repository provides `MongoSkillCatalog` for a persistent catalog through
`AddLariMongoPersistence(...)`, which creates a unique `(TenantId, Key)` index,
and `PostgresSkillCatalog` in the PostgreSQL persistence package.
The default activation store is process-local; a multi-node host can register
`AddLariRedisSkillActivationStore()` so a paused run can resume with its
activated skills on another node while the activation key exists. Redis uses a
10-minute TTL, so a run paused longer than that may need to read its skills
again. The orchestrator clears activation state when the run completes. These
stores are separate: MongoDB persists skill definitions; Redis shares
temporary run activation state. What a skill read keeps for the **conversation** is in neither: it is the `ActiveSkills` list of the chat session in the session store (memory, MongoDB or PostgreSQL), written through `IChatSessionStore.ActivateSkillAsync` / `RemoveActiveSkillsAsync`, so it survives a restart and is the same on every replica.

## Verification coverage

Source tests cover catalog validation and Markdown codec behavior in
`Lari.AI.Core.Tests`, skill discovery/loading and dynamic tool exposure in
`Lari.AI.Runtime.Tests`, and administration/import plus agent-binding journeys
in `Lari.AI.Api.Tests`. These tests exercise the adapter and runtime contracts;
they do not prove that a consuming application's authorization rules or
persistence configuration are correct.

Related guides: [Built-in tools](../runtime/built-in-tools.md),
[DI registration and tool discovery](../runtime/di-and-tool-discovery.md),
[host API](../web/host-api.md), and [modules](../modules/index.md).
