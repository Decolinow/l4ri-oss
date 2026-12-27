← [Documentation home](../README.md)

# Authentication and Administration

Lari.AI includes a tenant-aware authentication and administration layer for the hosting API and React web application.

## First-run Bootstrap

![First access form to create the administrator](../screenshots/ui/01-access-first-access.png)

*The first-access screen shown while the tenant has no users. See the [screenshot gallery](../frontend/screenshots.md#1-first-access).*

When no installation exists, the bootstrap flow creates:

- The `default` tenant (or the specified tenant ID);
- The initial system settings with default registration options;
- The first administrator, who holds the built-in `administrator` access profile (every tenant-level permission) and, on the membership, the two host-level permissions `lari.tenants.manage` and `lari.platform.view`.

The bootstrap endpoint (`POST /api/auth/bootstrap`) is anonymous and only creates the first administrator while the first tenant has no registered users. It returns the profile, not a session token; sign in separately after bootstrap. By default, any tenant ID can be bootstrapped. Set `Authentication:TenantBootstrapAllowlist` to a comma-separated list to restrict first-admin creation. The allowlist, conflict and credential checks all run before any write, so a rejected request leaves no tenant or global first-tenant setting behind. See the [host API guide](../web/host-api.md#authentication-tenant-and-rate-limit-ownership).

The [multi-tenant host example](../examples/multi-tenant-host.md) runs this flow end to end for two tenants (bootstrap and allowlist, tenant catalog, module enablement, secrets, budgets and run ownership) in a few seconds, offline.

## Authentication Methods

### Local Username/Email and Password

- `POST /api/auth/login` with `tenantId`, `email` (or `userName`/`identifier`), and `password`.
- Passwords are stored using PBKDF2-SHA256 with per-user salt.
- Successful authentication creates an opaque, revocable session token.
- Subject to brute-force lockout: 5 failed attempts lock the identifier for 15 minutes (per tenant+identifier).
- The session length, the minimum password length and the lockout are settings of the host: `Lari:Authentication:SessionLifetimeMinutes` (default 720, 12 hours), `MinimumPasswordLength` (default 10, which is also the lowest value), `MaxFailedSignIns` (default 5) and `LockoutMinutes` (default 15). A value outside its range stops the host at start and names the setting. A longer minimum applies to new accounts and to password changes; existing passwords are not checked. Common passwords are refused by a list inside the host.
- `Lari:Authentication:IdleTimeoutMinutes` (default 60, 0 turns it off) ends a session that is not used; the console also signs out after that long without keyboard or pointer input.
- `Lari:Authentication:RequireMfaForAdministrators` (default off) makes two-step verification mandatory for accounts that hold the Administrator profile or manage tenants and sign in with a local password. Until they enroll, their sessions only reach the account routes (`403` `mfa_enrollment_required` elsewhere), and they cannot turn it off. External sign-ins rely on the provider.
- `Authentication:BootstrapToken`, from a secret or an environment variable, is the setup code the first administrator must type on a new installation.
- `Lari:HumanChallenge:SiteKey` and `SecretKey` (Cloudflare Turnstile; the secret from a secret or an environment variable) turn on a human challenge after `AfterFailures` (default 3) failed sign-ins. A passed challenge is not held back by the lockout or by the per-identifier limit. A console that sends a content security policy has to allow `https://challenges.cloudflare.com` for scripts and frames.

### Self-Registration

- `POST /api/auth/register` with tenant, user details, and password.
- Off for a new tenant. Enable it per tenant in the system settings, or set `Authentication:SelfRegistrationByDefault=true` on the host to open it for the tenant created at bootstrap.
- New users receive the access profiles in the tenant's `defaultProfileIds` (`viewer` unless changed; `administrator` can never be a default).

### Password reset

- `POST /api/admin/users/{userId}/password-reset` (`lari.profiles.manage`) returns a single-use token valid for 24 hours. Hand it to the user; you never choose or see their password. You cannot issue one for a user who holds a permission you do not hold, or (without `lari.tenants.manage`) for an account that also belongs to another tenant.
- `POST /api/auth/password/reset` with `tenantId`, `token` and `newPassword` sets the password and ends the user's sessions.
- `POST /api/auth/password/forgot` with `tenantId` and `identifier` sends a 30-minute token to the account owner. It needs a host that registers an `IPasswordResetNotifier` (for example one that sends email); otherwise it answers `404`.
- The `@lari/web` console has the screens: **Forgot your password?** on the sign-in page (shown when the host can send reset links), **Reset password** on a row of the Users screen, and the new-password page at `/reset-password`. A notifier must link to that page as `https://<console>/reset-password#tenant=<tenantId>&token=<token>`; the fragment is never sent to a server.

A new password link revokes the one issued before for the same account: only the newest link sets a password. Links issued before this behaviour was
introduced no longer work; issue a new one.

### Google and GitHub OAuth

- `GET /api/auth/external/{provider}` initiates the OAuth flow.
- `GET /api/auth/external/complete/{provider}` handles the callback.
- `POST /api/auth/external/exchange` exchanges the one-time code for a session token.

**Account linking policy:**
- If a pre-existing account has **no local password** (created by a previous external login), the new external login is auto-linked.
- If the pre-existing account **has a local password**, authentication is refused outright, preventing account takeover via email squatting.
- If no account exists and registration is disabled, authentication fails without revealing whether an account exists.

Each provider can be independently enabled/disabled in system settings. The OAuth credentials (`ClientId`/`ClientSecret`) must be configured in `appsettings.json` or environment variables before enabling.

## Authorization

### Access profiles

Access is granted by **access profiles**: named sets of permissions. A user holds up to 10 profiles in a tenant and the effective access is the union of their permissions (there is no deny). The effective access is resolved on every request (from the stores, or from the Redis access cache when Redis is configured, which a change invalidates for every replica), so a change to a profile or to the profiles of a user applies on the next request, including in a run that is already executing; see [the access cache](../persistence/index.md#access-cache-redis) for the bounded exceptions. There are no direct per-user permissions, with one exception: the two host-level permissions below stay on the membership.

| Built-in profile | Permissions |
| --- | --- |
| `administrator` | Every tenant-level permission below (not the two host-level ones) |
| `developer` | `lari.runs.execute`, `lari.tools.execute`, `lari.tools.files.write`, `lari.tools.files.manage` |
| `operator` | `lari.runs.execute`, `lari.tools.execute`, `lari.tools.privileged`, `lari.tools.files.manage` |
| `viewer` | `lari.runs.execute` (the default for new self-registered users) |

The built-in profiles live in code, are read-only and are never stored; clone one to start a custom profile. Custom profiles are per tenant and managed in Administration, Access profiles ([API](../api/index.md#admin--access-profiles-apiadminaccess-profiles)). A profile can be deleted only when no user, agent or registration default references it. The name of a built-in profile the user holds is also emitted as a role (`Administrator`, `Developer`, `Operator`, `Viewer`), which is what a tool's or agent's `RequiredRoles` match; custom profiles emit no role (agents can require a profile by id with `RequiredProfiles`).

### Permission Model

Every admin route needs the permission of its area; without it the answer is `403` with `{ "message", "code": "permission_required", "permission" }`.

| Permission | Description |
| --- | --- |
| `lari.runs.execute` | Run agents and chat (`/api/lari/runs`, the chat endpoints); also required by the memory tools, which reach only the caller's own memories |
| `lari.tools.execute` | Required by tools whose descriptors declare it, by `write_file` and `replace_text` together with `lari.tools.files.write`, and by the workspace tools of a CLI agent; not a global check on every tool call |
| `lari.tools.privileged` | Required by tools that declare it and to approve a `Privileged`-risk call through the API or SignalR hub; also by `delete_file` and `move` together with `lari.tools.files.manage` |
| `lari.tools.files.write` | The built-in `write_file` and `replace_text` tools |
| `lari.tools.files.manage` | The built-in `delete_file` and `move` tools |
| `lari.runs.read_all` | Lists the runs of every user of the tenant (`GET /api/admin/runs`, `GET /api/admin/runs/filters`). Every list request is audited (`RunHistoryListed`) |
| `lari.runs.manage_all` | Approve, reject, resume, cancel and subscribe to runs owned by someone else (REST and hub), and the approvals inboxes; act on unassigned runs |
| `lari.memories.manage_all` | Read and delete another user's memories |
| `lari.media.manage_all` | List and delete another user's media (`api/admin/media?userId=`), audited |
| `lari.memories.read_all` | Read the memory graph, the memories behind it and the export of another user, without the power to delete. Every view is audited (`MemoryGraphViewed`, `MemoryGraphMemoryRead`, `MemoryExported`) |
| `lari.profiles.manage` | Users and their profiles, access profiles, the permission catalogue and the registration defaults |
| `lari.agents.manage` | Agents, tools, agent providers, hook commands, placeholders and prompts |
| `lari.system.configure` | System, context and presentation settings |
| `lari.knowledge.manage` | RAG collections and policies, source downloads, memory policy and ranking, the graph explorer |
| `lari.integrations.manage` | Managed API tools, MCP servers and their OAuth sign-in |
| `lari.audit.read` | The security audit trail |
| `lari.billing.manage` | Budgets, price overrides, the pricing catalogue and overview, usage rollups, repricing and the export |
| `lari.usage.read` | The usage analytics |
| `lari.secrets.manage` | The tenant's secrets |
| `lari.status.view` | The tenant part of the system status |
| `lari.channels.simulate` | The WhatsApp simulator: fake phones, messages and attack commands |
| `lari.tenants.manage` | **Host-level**, on the membership: the tenant catalog and host pricing writes. No profile can hold it |
| `lari.platform.view` | **Host-level**, on the membership: shows the `host` section of `GET /api/admin/system/status` (host persistence, dependency health, retention, limits, backup, storage provider, telemetry hosts, remote MCP hosts, build), the host part of the support report and the install-wide part of `GET /api/admin/system/storage`. `lari.tenants.manage` does not open it. No profile can hold it |

Tools can declare permissions of their own (a name such as `mail.send`); they appear in the catalogue (`GET /api/admin/permissions`) so a profile can include them. For tool calls, the default runtime checks only the live descriptor's `RequiredRoles` and `RequiredPermissions` (a matching role is sufficient; all listed permissions are required), and an `administrator` passes those requirements, tool-defined ones included. A descriptor with neither list is allowed without an authenticated profile. Risk controls approval separately: `Destructive` and `Privileged` calls require approval, but `lari.tools.privileged` is not automatically required to invoke a tool unless its descriptor declares it.

### Granting access (delegated administration)

A caller may hand on only what it holds. The rule is the same on every route that changes access: `PUT /api/admin/users/{userId}`, `POST /api/auth/profiles`, `PUT /api/admin/tenants/{tenantId}/access/{userId}`, the registration defaults in `PUT /api/admin/settings` and the access-profile routes.

- A profile can be assigned, or put in the registration defaults, only if each of its permissions is held by the caller; otherwise `403 grant_not_allowed`. The same applies to the permissions of a profile being created or edited, and a profile that holds something the caller lacks cannot be edited or deleted by them (`403 profile_more_powerful`).
- The target counts too: a caller cannot deactivate a user, or remove a profile from a user, if that would take away a permission the caller does not hold (`403 profile_more_powerful`). A delegated profile manager can therefore manage people up to their own level, never above it.
- A profile that holds a **governance** permission (the catalogue marks them) cannot be a registration default (`400 governance_not_allowed_as_default`); the built-in Viewer and custom profiles with only non-governance permissions can. Changing the registration defaults or the self-registration switch needs `lari.profiles.manage` as well as `lari.system.configure`.
- Binding a secret to an integration, or changing where an integration that carries a secret connects, needs `lari.secrets.manage` as well as `lari.integrations.manage`; changing the endpoint of a provider module that has credentials needs it as well as `lari.system.configure`.
- An `administrator` may also put tool-defined permissions in a profile, because an administrator already passes every tool's permission check. **Exception: grant-restricted permissions.** A module (or the host) can declare a permission grant-restricted in the catalogue (`restrictedGrant: true` in `GET /api/admin/permissions`). Nobody can grant it unless they hold it themselves, an `administrator` included: adding it to a profile, or assigning a profile that contains it, is `403 grant_not_allowed` with `reason: "restricted_grant"`, an administrator who lacks it cannot edit or delete a profile that contains it (`403 profile_more_powerful`), a clone leaves it out (`droppedPermissions`), and the permissions list shows it as not grantable with the reason. Every refusal is audited as `AccessGrantRefused` with the reason. See [Grant-restricted permissions](#grant-restricted-permissions).
- The host-level permissions are handed on only by someone who holds them, typically the bootstrap administrator.
- On an update only what is newly added is checked; removing access is always allowed.
- A caller cannot change their own profiles or deactivate themselves (`cannot_change_own_access`), and a tenant always keeps at least one active user with the `administrator` profile (`last_administrator`).
- Self-registration and external sign-in never give a new account a host-level permission or the `administrator` profile.
- Refusals are audited (`AccessGrantRefused`); successful changes are audited as `AccessProfileCreated`, `AccessProfileUpdated`, `AccessProfileDeleted`, `UserAccessChanged`, `UserDeleted` and `UserDataErased`.

#### Grant-restricted permissions

A permission that must stay under separation of duties (for example a permission for privileged operations of a module) is declared by the module that owns it as grant-restricted. What that means for a tenant administrator:

- The built-in `administrator` profile does **not** include a grant-restricted permission, and being an administrator does not let you grant it. Only a custom profile holds it, and only a person who holds it can create or edit that profile, assign it to a user or make it a registration default.
- The first person to hold it comes from the host setting `Authentication:BootstrapRestrictedPermissions` (comma-separated ids, empty by default). When the first administrator is created, the host also creates a custom profile named `Bootstrap restricted permissions` with those ids and assigns it to that person, who can then hand it on. Only the first tenant gets a holder from this setting; a tenant that already exists, or one created later with `POST /api/admin/tenants`, gets none, and the host operator seeds one directly in the store.
- The rule is applied from the permission catalogue of the tenant. A module that lists its permissions only while it is enabled leaves them unrestricted while it is disabled, and an administrator could then assign a profile that holds one: the module must list a restricted permission for every tenant, enabled or not.
- Removing a profile from a user is never refused for this reason, so an administrator who lacks the permission can unassign its only holder. Keep at least two holders; recovery after the last one is lost is a store write.
- The rule restricts who may **grant** the permission. Whether an administrator may **use** the module's endpoints is decided by the module (a module that wants separation of duties checks the permission claim alone, not the Administrator role).

A profile that references an id that no longer resolves contributes nothing, and the counter `lari.access.unknown_profile` increases ([observability](../observability/index.md)).

### Service accounts

Some accounts are used by a service, not by a person (for example the user that scheduled agent stages run as). The host operator names them in `Authentication:ServiceAccountUserIds`, a comma-separated list of user ids (empty by default). The API then returns `isServiceAccount: true` for them, and the Users screen marks each one "Service account" and offers no Edit.

The list only describes the accounts: it grants and removes nothing, and it cannot be changed through the API. Because the screen offers no Edit for a listed account, give it its access profiles before you list it; to change them or deactivate it later, use `PUT /api/admin/users/{userId}` or remove the id from the list for a moment.

### Tool Authorization

Tool execution is checked immediately before invocation. A tool may declare:

- Required roles (the names of the built-in profiles the user holds);
- Required permissions;
- Risk level (`ReadOnly`, `Write`, `Destructive`, `Privileged`);
- Whether human approval is required.

Tools with `Risk >= ToolRisk.Destructive` require approval by default. Denied calls produce a structured `ToolAuthorizationDenied` event.

### Run Ownership

- Tenant and user ownership are checked for runs, subscriptions, approvals, and resumption.
- Unassigned runs (empty `UserId`) require `lari.runs.manage_all` to approve, reject, or subscribe.
- The run's actual owner may always act on their own runs.

## Administration Console

![System settings tab of the admin console](../screenshots/ui/51-system-settings.png)

*System settings; every admin tab is shown in the gallery. See the [screenshot gallery](../frontend/screenshots.md#51-system-settings).*

The React administration console provides:

- **System settings**: Registration options, default access profiles, default agent, DefaultAgent context blocks, provider configuration; the regional settings are on the System Regional tab.
- **Users**: Activation and the access profiles of each user.
- **Access profiles**: Create, edit, clone and delete custom profiles from the permission catalogue and see who uses each one (`lari.profiles.manage`).
- **Tenants**: Tenant catalog, single/multi-tenant mode and cross-tenant user access (`TenantCatalogManage` policy). The first tenant cannot be suspended or deleted (`409`, enforced by every tenant store), and an administrator cannot suspend or delete the tenant they are signed in to (`409`). Background work does not run for a suspended or deleted tenant: scheduled triggers, document indexing, memory embedding and graph extraction, the continuation of runs whose question or tool approval expired, WhatsApp replies and approved background actions. Documents, memory jobs, waiting runs and unsent WhatsApp messages are kept and go on when the tenant is active again; a WhatsApp message received meanwhile is not answered.
- **Agents**: Create, edit, delete agents with model or CLI execution profile, prompt, tools, skills, delegation, knowledge bases and policies; reset a module-owned agent to its default. The API also sets a response schema for a model-loop agent so its answer must follow a JSON Schema ([API](../api/index.md#response-schema-of-an-agent), [behavior](../runtime/execution-loop.md#structured-output)); the agent editor has a Response schema section for it (a name, the schema document and a strict switch; not offered for CLI agents). The editor also sets the model's reasoning effort and output (selects that start at "Not set", not offered for CLI agents) and the delegation mode (selected agents only, all visible agents, or first-level agents); see [reasoning and delegation mode](../api/index.md#reasoning-and-delegation-mode-of-an-agent). Hooks (an action run when a run event is published) are set here too; `ExecuteTool` hooks are available to any tenant administrator, host-command hooks only for tenants the operator lists in `Runtime:Hooks:CommandHookTenants` (see [hooks](../runtime/hooks-and-placeholders.md#authoring-hooks-through-the-admin-api)).
- **Pricing**: One screen with the price in force for every model and its source (override, host config, provider, catalog or unknown), how prices are resolved, and host-wide overrides of any price of any model kind with a note, a cost preview and a revert to the table price; it replaces the former Embedding pricing and Model pricing screens ([billing](../core/billing-and-pricing.md#pricing-screen)).
- **Budgets**: Create and manage tenant, user or agent budgets (currency or tokens, with periods and alert thresholds) and view progress.
- **RAG**: Collections, documents, upload preview, batch import limits, search policies and search preview. The switch **Allow downloading source documents** (off by default) and the per-document **Source download** choice, at upload, at import and later, control [who can download the files](../rag/index.md#downloading-source-documents).
- **API Tools**: HTTP endpoint tool configuration with typed parameters, headers, templates, and testing. Authentication (none, bearer, API key header or basic) refers to a secret by its key; the credential value is never typed here or shown.
- **MCP Servers**: Register, discover, review, and enable MCP tools. The transport is a select: stdio (a local process, with environment variables that are plain values or references to secrets read when the process starts), HTTP (Streamable HTTP) or SSE; the last two take a URL and an optional bearer or API key header taken from a secret, and need the host operator to list the host in `Lari:Runtime:Mcp:AllowedHosts` (the form says so). When the operator has turned on the OAuth sign-in (`Lari:Runtime:Mcp:OAuth:Enabled`, off by default), a remote server can use "Sign in with OAuth" instead of a header: an optional client id (and the secret holding its client secret) for a client registered by hand, and optional scopes. The row then shows a status chip (Not connected, Connected, Needs authorization, Authorization failed) and the buttons Connect, Reconnect and Disconnect. Connect opens a review of the authorization server, the scopes, how the client is registered and the return address; "Continue to sign in" sends the browser to the provider, which returns to the console page `/oauth/mcp/callback` that finishes the connection and shows the result. The connection is shared by the whole tenant, so only administrators see and use it. A server that needs authorization again also appears as a warning on the System status screen. See [MCP servers](../runtime/mcp-servers.md#oauth-sign-in).
- **Webhooks**: The outbound webhooks of the tenant (needs `lari.integrations.manage`). Create a webhook with a public https address and the event types it wants (`run.completed`, `run.failed`, `approval.requested`, a prefix such as `run.*`, or `*`), enable or disable it, send a test event, rotate its signing secret and delete it. The secret is shown once, in a dialog, when the webhook is created or its secret rotated, and is never listed. Below the list, the delivery log shows the status, the attempts and the last answer of each delivery, with a manual resend. See [Admin webhooks](../api/index.md#admin--webhooks-apiadminwebhooks).
- **Personal tokens**: The personal access tokens of the tenant, read from `GET /api/admin/personal-tokens` (needs `lari.profiles.manage`): name, owner, permissions count, status (active, revoked or expired), expiry and last use, with Revoke for an active token. Values are never shown; a person creates a token for themselves under **Preferences, Access tokens** or through `POST /api/me/tokens`.
- **Placeholders**: Manage `${{name}}` variable substitutions.
- **Prompts**: Manage reusable prompt templates and tenant overrides used by `${{prompt:key}}` ([guide](../prompts/index.md)).
- **Skills**: Manage the tenant skill catalog and import or export `SKILL.md` files ([guide](../skills/index.md)).
- **Secrets**: Write-only tenant secrets referenced as `${{secret:key}}`.
- **Modules**: Tenant enablement, module parameters, the active vector store and capability backend bindings; storage provider preferences (the usage is chosen from the usages the host registers, or typed). Secret module parameters are returned masked (`****`) for both their value and their declared default.
- **Memory governance**: Configure retention policies, ranking and search templates, and audit memory operations.
- **Usage and audit**: Usage analytics (`/api/admin/analytics/usage`), embedding price overrides (provider and model chosen from the enabled model providers and their catalogs, with a custom entry) and the security audit trail (and the memory audit trail), both filtered by a searchable select of users.

Every page above is a client of the routes in the [API reference](../api/index.md); the frontend itself is documented in [Frontend](../frontend/index.md).

### Who acted, after the account is gone

A security audit event keeps the name of who acted (`actorName`), so screens still show it after the account is deleted and to readers who cannot list
users. Erasing a person's data removes that name; an event without one says there is no record of who it was.

### Access check on approvals

Every way of approving (approvals screen, live connection, backup approver, background action, plan and CLI request) asks the registered
`IApprovalAccessCheck`s whether the approver reaches what the action belongs to, so a host can refuse an approver who lacks access to it. The check
runs on the server. Not yet proven in a running installation.

## Tenant Locale, Currency and Time Zone

Each tenant carries presentation settings that clients use to format numbers, money and dates:

| Setting | Format | Default |
|---|---|---|
| `locale` | BCP-47 language tag such as `en-US` or `pt-BR`; normalised (`pt-br` becomes `pt-BR`) | `en-US` |
| `currency` | ISO 4217 code such as `USD` or `BRL`; optional, stored uppercase | none |
| `timeZone` | IANA time zone id such as `America/Sao_Paulo` | `UTC` |

They are stored on the tenant settings record, so the in-memory, MongoDB, PostgreSQL and Redis stores persist them with the rest of the settings and tenants created before the setting existed read back with the defaults.

An administrator reads and replaces them with `GET` and `PUT /api/admin/presentation-settings` (the permission `lari.system.configure`, like the other tenant settings). The `PUT` body replaces the whole value, so an omitted field returns to its default:

```json
{ "locale": "pt-BR", "currency": "BRL", "timeZone": "America/Sao_Paulo" }
```

An invalid value returns `400` with `application/problem+json`; `detail` (also repeated as `message`) names the field. `GET /api/admin/settings` also returns the values as `presentation`, and `PUT /api/admin/settings` accepts an optional `presentation` object with the same shape; when it is omitted the stored values are kept.

Every signed-in client receives the effective values as optional `locale`, `currency` and `timeZone` fields on the profile returned by login, registration, MFA verification, tenant switch, external sign-in and `GET /api/auth/me`. `GET /api/auth/status` returns the same three fields for the tenant it describes, so a sign-in screen can format before authentication. `currency` is `null` when the tenant has none.

In the web console, the **Regional** tab of System holds the regional settings (locale, default currency, time zone, with a preview); it is a tab of its own next to Settings, and saves on its own. Saving it calls `PUT /api/admin/presentation-settings`, shows the validation message of a rejected value, and reloads the signed-in profile so every screen follows the new values without a page reload. Hosts that embed `LariApplication` can override the locale with its optional `locale` prop; modules read the effective values with `useLariLocale()` and format with `useFormatters()` from `@lari/web/ui` or `@lari/web/sdk`.

## Memory Governance

![Memory policies tab with the tenant memory policy and ranking strategy](../screenshots/ui/33-memory-governance.png)

*The memory policy screen. See the [screenshot gallery](../frontend/screenshots.md#33-memory-governance).*

Long-term memory tools (`save_memory`, `search_memory`) use
`MemoryGovernancePolicy` to decide whether the tenant or agent may use memory
and whether stored records expire:

- **Tenant-wide policy**: Default for all agents in the tenant.
- **Per-agent override**: Optional policy scoped to a specific `AgentId`, with fallback to the tenant policy when no override exists.
- **Retention**: Configurable `RetentionPeriod` in days. The retention sweep currently processes tenant-wide policies only; an agent-scoped retention value is stored but not enforced by the sweep.
- **Audit trail**: Memory writes, searches and deletions are recorded in `IMemoryAuditStore` and queryable via `/api/admin/memory-policy/audit`.

Governance policies are persisted in MongoDB (`MongoMemoryPolicyStore`), PostgreSQL or in memory, depending on the host configuration. Search configuration is separate: named `MemoryPolicy` templates are created under `/api/admin/memory/policies` and can be bound to an agent through `MemoryPolicyId`; tenant/agent ranking settings are managed at `/api/admin/memory/ranking-policy`. The template and ranking stores are in-memory by default and durable through the opt-in `AddLariMongoMemoryPolicyStores()` (MongoDB) and `AddLariPostgresMemoryPolicyStores()` (PostgreSQL); Redis has no adapter for them, so with Redis alone these settings are lost on restart. See [Memory and identity contracts](../core/budgets-memory-identity.md#search-configuration).

### Retrieval settings

Administration, Memory, **Governance** has the secondary tabs **Tenant policy**, **Agent override** and **Audit trail**; **Templates** is its own tab of Memory. The tenant policy, the agent override and every template share the same retrieval fields, with the same limits and the same messages as the server:

| Field | Meaning |
| --- | --- |
| Strategy | How the tiers are combined: score merge (default), recency + importance, weighted fusion, reciprocal rank fusion or graph-boosted. A short help text under the list says what the strategy uses. Graph-boosted shows a warning when the memory graph recall is off on the host, because searches then run as score merge. |
| Minimum score | A floor, 0 to 1, on each memory's best raw tier score, applied before the ranking. Empty keeps every memory. |
| Candidates per backend | How many candidates each tier returns (1 to 50). |
| Final results | How many memories a search returns (1 to 20). |
| Full text weight, Vector weight, Graph weight | The weight of each tier for weighted and reciprocal rank fusion, 0 to 1. The line under the fields shows the weights in effect. Score merge and recency + importance ignore them. |
| RRF k | The constant of reciprocal rank fusion, 1 to 1000 (default 60). |
| Recency half-life (hours), Importance weight | For recency + importance: after one half-life the recency boost halves; the importance weight is the share of the boost that comes from importance (1 to 5, normalised), the rest from recency. |
| Rerank with a model | Lets a model reorder the best candidates before the final cut. It costs one model call per search. |
| Rerank model | The registered chat client that reranks; empty is the default chat client of the tenant. The list is the registered clients of the host. |
| Candidates to rerank | How many candidates the model sees (1 to 50, default 20). |
| Auto-inject token budget | The size of the automatic recall block in tokens (default 1000, at most 4000). |
| Use the previous message for short follow-ups | Searches a short message (under 60 characters) together with the previous one. On by default. |

The agent override and the templates save every ranking field together, so a field is not reset by saving another one. An agent that is bound to a template uses the template's settings and not the override. See [Rerank with a model](../core/budgets-memory-identity.md#rerank-with-a-model), [Ranking strategies](../core/budgets-memory-identity.md#ranking-strategies) and [Automatic recall](../core/budgets-memory-identity.md#automatic-recall).

![Tenant policy with the ranking strategy set to reciprocal rank fusion, the tier weights and RRF k](../screenshots/ui/145-memory-policy-ranking.png)

*Tenant policy with the ranking strategy set to reciprocal rank fusion, the tier weights and RRF k. See the [screenshot gallery](../frontend/screenshots.md#145-memory-policy-ranking-strategies).*

![Tenant policy with rerank with a model and context auto-injection switched on](../screenshots/ui/146-memory-policy-retrieval.png)

*Tenant policy with rerank with a model and context auto-injection switched on. See the [screenshot gallery](../frontend/screenshots.md#146-memory-policy-results-rerank-and-auto-injection).*

![Agent override form of one agent with the same retrieval fields as the tenant policy](../screenshots/ui/150-memory-agent-override.png)

*Agent override form of one agent with the same retrieval fields as the tenant policy. See the [screenshot gallery](../frontend/screenshots.md#150-memory-policy-agent-override).*

![New memory policy template with the tiers and the graph-boosted strategy](../screenshots/ui/151-memory-template-editor.png)

*New memory policy template with the tiers and the graph-boosted strategy. See the [screenshot gallery](../frontend/screenshots.md#151-memory-policy-template-editor).*

### Embedding and re-embedding

![Memory embedding section after a change was refused because the stored vectors were made with another embedding, with the Start the re-embedding button](../screenshots/ui/147-memory-policy-embedding.png)

*Memory embedding section after a change was refused because the stored vectors were made with another embedding, with the Start the re-embedding button. See the [screenshot gallery](../frontend/screenshots.md#147-memory-policy-embedding-change-needs-a-re-embedding).*

The tenant policy has a section **Memory embedding** with **Embedding module**, **Embedding model** and **Dimensions**. An empty field follows the host default. Once the tenant holds vectors made with one embedding, a different choice is refused with the reason shown until the memories are re-embedded, because vectors of two models cannot be mixed; the section shows the embedding in use, the one that waits and a warning when the host default moved under the recorded embedding. The embedding is a setting of the whole tenant, not of an agent.

The card **Re-embedding and backfill** shows the current or last run (re-embedding or backfill, its state, its target embedding and a progress bar with the counts of queued, done, waiting, running and failed jobs), starts a run (**Start re-embedding** with the embedding of the policy, or **Start backfill** for the memories that never reached the vector tier), cancels the active run, or one that stopped on dead jobs (**Cancel the run**; it drops what the run built, and a drop that fails is retried by the service), and shows the vector queue: pending, running, failed and dead jobs, with the jobs that need attention listed with their error code and a **Requeue** action for one job or for all of them (the memory of a job is shown only to an administrator who also has `lari.memories.read_all`). A run goes on in the background and searches keep using the current vectors until the switch. A run that stopped on dead jobs continues after the jobs are requeued. The routes are in the [API reference](../api/index.md#admin--memory-embedding-apiadminmemoryembedding) and the mechanics in [Embeddings and the vector tier](../core/budgets-memory-identity.md#embeddings-and-the-vector-tier).

![Re-embedding and backfill card with a completed run and the vector queue](../screenshots/ui/149-memory-policy-reindex.png)

*Re-embedding and backfill card with a completed run and the vector queue. See the [screenshot gallery](../frontend/screenshots.md#149-memory-policy-re-embedding-and-backfill).*

### Memory observability

The **Memory retrieval** section of the Grafana dashboard `lari-rag` shows the rerank outcomes, the ranking strategy that ran, the searches that ran another strategy than the policy asked for, tier failures, searches with no result, memories returned per search, the vector queue (waiting and oldest job), the vector job attempts and why writes were queued, the re-embedding runs and the automatic recall. Eight alerts cover the same signals (`LariMemoryVectorQueueStuck`, `LariMemoryVectorDeadJobs`, `LariMemoryTierErrors`, `LariMemoryRerankFailing`, `LariMemoryRankingDegraded`, `LariMemoryEmptySearchesHigh`, `LariMemoryReindexFailed`, `LariMemoryReindexStuck`); see [Alerts](../operations/alerts.md) and [Observability](../observability/index.md).

![Grafana dashboard RAG and memory with the Memory retrieval row opened](../screenshots/ui/152-grafana-rag-memory.png)

*Grafana dashboard RAG and memory with the Memory retrieval row opened. See the [screenshot gallery](../frontend/screenshots.md#152-grafana-memory-retrieval-row).*

## Memory graph

![Memory Graph tab in the memory map mode](../screenshots/ui/139-memory-graph.png)

*Memory Graph tab in the memory map mode. See the [screenshot gallery](../frontend/screenshots.md#139-memory-graph-tab-memory-map).*

![Memory Graph tab in the entities and relations mode with a denied relation as a dashed line](../screenshots/ui/140-memory-graph-entities.png)

*Memory Graph tab in the entities and relations mode with a denied relation as a dashed line. See the [screenshot gallery](../frontend/screenshots.md#140-memory-graph-tab-entities-and-relations).*

The **Graph** tab of Administration, Memory draws what the install remembers about one user. Choose the **Memory map** (the user, their memories and the categories, tags and agents that group them; it works with no extraction) or **Entities and relations** (the people, places, organizations and other things the memories mention, joined by relations, each backed by a quote from the memory; it needs `Memory:Graph:Enabled` and a graph storage module). Every user sees their own graph; picking another user needs `lari.memories.read_all` and each view is written to the security audit trail. Selecting a node opens a drawer with its neighbours and the quotes behind it, with the quote highlighted inside the memory; a denied statement ("does not live in Porto") is drawn in its own style. A list view shows the same data as a table for keyboard use. The **Jobs** area lists the extraction jobs of the user with their error code and retries the failed ones. **Test extraction** runs the extractor on a pasted text (at most 4000 characters) and shows what it would keep, without writing anything.

The **List** view shows the same graph as tables (nodes, and relations with their evidence), and the state tags say by words what the colour says: **checked** (the second model call confirmed the relation against the memory text), **denied** (the memory says the user does not or no longer does it), **waiting** and **failed** next to the counts. Failed extraction jobs are listed under the picture with their error code and a **Retry these jobs** button.

![The entities and relations as tables, with checked and denied tags](../screenshots/ui/141-memory-graph-relations-list.png)

*The entities and relations as tables, with checked and denied tags. See the [screenshot gallery](../frontend/screenshots.md#141-memory-graph-tab-list-view).*

![Drawer of an entity with its denied relation and the highlighted evidence quotes](../screenshots/ui/142-memory-graph-entity-drawer.png)

*Drawer of an entity with its denied relation and the highlighted evidence quotes. See the [screenshot gallery](../frontend/screenshots.md#142-memory-entity-drawer).*

A memory opened from the map shows its text and what was extracted from it ([image](../frontend/screenshots.md#143-memory-memory-drawer-in-the-graph)). **Test extraction** runs the extraction on a pasted text (at most 4000 characters) and shows the entities and relations it would keep, without saving anything; the call is billed like an extraction.

![Test extraction with a pasted text and the entities and relations it found](../screenshots/ui/144-memory-graph-test-extraction.png)

*Test extraction with a pasted text and the entities and relations it found. See the [screenshot gallery](../frontend/screenshots.md#144-memory-test-extraction).*

The Governance tab of the tenant memory policy has a section **Memory graph extraction**. It sets whether this tenant extracts (follow the host, on, or off), the provider and model of the extraction and of the relation check, the verification mode and the minimum confidence. An empty field follows the host setting, then the default chat provider of the tenant. The host switch `Memory:Graph:Enabled` is the master switch: the tenant can turn the extraction off, but a host that has it off cannot be overridden from the policy. The provider and model lists are the ones of the agent editor; without `lari.agents.manage` the list of providers is not available and the names are typed instead. A provider that is not enabled for the tenant, or a model the provider does not offer, is refused when saving, with the reason shown. A line under the form, and on the Graph tab, shows the provider and model in effect and whether they come from the memory policy, the host setting or the default provider of the tenant. The change is recorded in the security audit trail as `MemoryGraphPolicyChanged`. Saving the section needs `lari.knowledge.manage`.

![Memory graph extraction section of the tenant policy](../screenshots/ui/148-memory-policy-graph-extraction.png)

*Memory graph extraction section of the tenant policy. See the [screenshot gallery](../frontend/screenshots.md#148-memory-policy-graph-extraction).*

The extraction is **off by default** (`Memory:Graph:Enabled`), costs one chat call per saved memory plus one for the relation check when on, and only reads memories saved after it was turned on. See the [memory guide](../core/budgets-memory-identity.md#memory-graph) for how it works and its settings, and the [API reference](../api/index.md#admin--memory-graph-apiadminmemorygraph) for the routes.

## Budgets

![Budgets and limits with live progress](../screenshots/ui/71-budgets-limits.png)

*The budgets screen with live progress. See the [screenshot gallery](../frontend/screenshots.md#71-budgets).*

Budgets may limit currency or tokens for a tenant or a specific user:

- **Periods**: Daily, Weekly, Monthly, Lifetime.
- **Alert thresholds**: Configurable percentage (default 80%) for warnings.
- **Enforcement**: The runtime validates budget access before starting a run and records usage and calculated cost.
- **Granularity**: A budget can be tenant-wide, scoped to one user, scoped to one agent, or both. Every active budget that applies to the caller is evaluated and the most restrictive one decides: a user-specific budget does not override a tenant-wide one, it adds another limit. Token budgets also carry per-conversation and per-embedding caps.

The model, the evaluation rules, reservations and the analytics report are in [Billing and pricing](../core/billing-and-pricing.md).

## Persistence Options

Authentication profiles, settings, budgets, RAG catalogs, integration catalogs, and placeholders have four persistence options:

| Option | Setup | Use Case |
| --- | --- | --- |
| In-memory | Default (no configuration) | Development and evaluation |
| MongoDB | `ConnectionStrings:Mongo` in the community host (the default of the Compose and Helm installs), or `AddLariMongoPersistence(...)` | Persistent single or multi-instance |
| PostgreSQL | `AddLariPostgresPersistence(...)` (`Lari.AI.Persistence.PostgreSql`) | Persistent single or multi-instance; implements the full Core store set |
| Redis | `ConnectionStrings:Redis` in the community host (`AddLariRedisDistribution`), or the individual `AddLariRedis*` registrations | Locks and cancellation flags shared by replicas (never persistent state); run events, claim replay and step idempotency have their own registrations |

In the community host MongoDB is selected by configuration: set `ConnectionStrings:Mongo` (and `Lari:Persistence:Mongo:Required=true` to fail start-up when it is missing; `Lari:Persistence:Mongo:Database` names the database, default `lari`). It then holds users, module configuration, secrets, agents, chat sessions and run history across restarts, and `/health/ready` reports it. Redis (`ConnectionStrings:Redis`, `Lari:Persistence:Redis:Required`) is optional and is never a persistence provider: it only supplies locks and cancellation flags and shows as a non-core module, and Redis alone leaves the host in memory (the host logs a warning), so it is not a multi-replica profile. See the [Api README](../../Lari/Lari.AI.Api/README.md#persistence). Login attempt tracking uses the counter of the provider (`MongoLoginAttemptStore`, `PostgresLoginAttemptStore`, or the in-memory one), and with `ConnectionStrings:Redis` the Redis counter first (`RedisFirstLoginAttemptStore`) with the provider's counter as the fallback, so a lockout survives an API restart and is shared by replicas. Some policy stores are opt-in registrations on top of the core adapter: the memory policy-template and ranking-policy stores (`AddLariMongoMemoryPolicyStores()`, `AddLariPostgresMemoryPolicyStores()`), the RAG search policy store (`AddLariMongoRagPolicyStore()` in `Lari.AI.Persistence.MongoDB.Rag`, `AddLariPostgresRagPolicyStore()`) and the tenant storage preference store (`AddLariMongoStoragePreferenceStore()`, `AddLariPostgresStoragePreferenceStore()`). Without one of them the in-memory default is used and the policies are lost on restart. Store-by-adapter detail is in [Persistence](../persistence/index.md).
