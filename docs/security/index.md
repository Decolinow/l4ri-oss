← [Documentation home](../README.md)

# Security

![Security audit trail with tool approvals, pricing changes and background action decisions, and the Hide sign-ins switch](../screenshots/ui/72-audit-trail.png)

*The security audit screen. Secrets are write-only and appear as an encrypted key list ([secrets screen](../frontend/screenshots.md#64-secrets)). See the [screenshot gallery](../frontend/screenshots.md#72-security-audit).*

Lari.AI enforces security at multiple layers: network, authentication, authorization, tenant isolation, tool governance, and input validation. This document covers the implemented security controls.

> To report a vulnerability, use the [Lari.AI repository's security advisory form](https://github.com/Decolinow/l4ri-oss/security/advisories/new).

## Input and output guardrails

Layered checks on model input, output, tool calls and retrieved content, off by default: [guardrails](guardrails.md).

## SSRF Protection

### `OutboundHttpPolicy`

Managed HTTP API tools and the `fetch_url_content` local tool call through `OutboundHttpClients`
(`Lari.AI.Runtime.Security`), whose clients are protected by `OutboundHttpPolicy`. The type is separate from `HttpClient` on
purpose: a client registered by a host, or by any `AddHttpClient` call, cannot take its place.
`OutboundHttpClients.FromUnguarded` replaces it with a client that has no check (tests and offline hosts only).

- **No auto-redirect:** `AllowAutoRedirect = false` prevents following redirects into internal targets.
  Managed API tools never follow redirects (they carry operator credentials). `fetch_url_content` follows up to five redirects by hand, through the same client, so each hop is validated.
- **Private range blocking:** The `ConnectCallback` resolves the target host and rejects connections to:
  - Loopback (`127.0.0.0/8`, `::1`)
  - RFC 1918 private (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`)
  - Link-local (`169.254.0.0/16`, including `169.254.169.254` metadata endpoint)
  - Carrier-grade NAT (`100.64.0.0/10`)
  - IPv6 unique-local (`fc00::/7`) and site-local
  - The Azure platform address `168.63.129.16`
  - IETF protocol assignments and documentation ranges (`192.0.0.0/24`, `192.0.2.0/24`, `198.51.100.0/24`, `203.0.113.0/24`), benchmarking (`198.18.0.0/15`)
  - Multicast and reserved (`224.0.0.0/4`, `240.0.0.0/4`, which includes the broadcast address)
  - IPv6 multicast (`ff00::/8`) and documentation (`2001:db8::/32`)
  - IPv4-mapped, IPv4-compatible, NAT64 (`64:ff9b::/96`), 6to4 (`2002::/16`), Teredo and ISATAP addresses: the embedded IPv4 address is checked against the same list
  - Local-use NAT64 (`64:ff9b:1::/48`)
- **DNS-rebind safe:** The name is resolved once, at socket connect time, every address it returns is checked, and only those addresses are tried.
- **No shared state:** cookies are off and the ambient proxy is ignored.

### Internal targets of API tools

An API tool that must call a service of the same network (a search engine or another service of the cluster) needs the
operator to name its host:

```json
{ "Lari": { "Runtime": { "OutboundHttp": { "AllowedPrivateHosts": [ "searxng.tools.svc.cluster.local" ] } } } }
```

The list takes exact host names or IP literals (an indexed list or a comma-separated value). A listed host may resolve to a
loopback, private, carrier-grade NAT or unique-local address. Link-local, cloud metadata, unspecified and multicast
addresses stay blocked. The list applies to managed API tools only, never to `fetch_url_content`, whose address comes from
the model. Providers with their own operator list (ComfyUI `PrivateHostNames`, MCP `AllowedHosts`) are unaffected.

### Addresses named by a provider

Downloads of generated media, the TikTok upload URL, the WhatsApp media URL and the Pollinations result URL come from a
remote response. Those connections refuse a private, link-local or metadata destination; the TikTok and WhatsApp clients
still accept the origin the operator configured. These handlers use the host's ambient proxy when there is one, and the
destination rule then belongs to the proxy.

### API tool path arguments

An argument used in the path of an API tool's endpoint template cannot be `.` or `..` (after trimming): the URI parser would
merge `.../items/../public` into `.../public` and the model could reach a sibling path with the tool's credentials. The call
is refused with an `ArgumentException`; values that merely contain dots (`v1.2`, `file.txt`) work. As a second check the
number of path segments of the final URI must equal that of the template. The host, port and scheme stay fixed by the template.

### Provider endpoint policy

A provider client sends an API key or an access token to a base URL that a tenant can store, so every provider that
carries a credential checks that URL against a host list the operator owns. `ProviderEndpointPolicy`
(`Lari.AI.Core.Providers.Domain`) requires an absolute https URL without user info, query or fragment on a host listed in
`Lari:Providers:{Name}:AllowedBaseHosts` (exact name or subdomain; an IP literal, `localhost` or `*.localhost` only by
exact entry). A tenant can only narrow the list. A rejected URL throws an `ArgumentException` that names the provider and the
host, never the key, before any request is made, and the named client does not follow redirects, so the key cannot reach a
second host. Every provider with a tenant-resolved endpoint enforces it (Anthropic, ElevenLabs, OpenAI speech and image, OpenRouter, Z.AI, Runway, Pollinations, Google media, Gemini on the base URL; Vertex AI `ApiEndpoint` and Bedrock `EndpointOverride` after normalizing the endpoint). Anthropic additionally refuses `http` unless the operator sets `Lari:Providers:Anthropic:AllowInsecureLoopback=true` for an exactly listed loopback host. The VoiceStudio adapter applies it too, with an empty default list: nothing is accepted until the operator sets `Lari:Providers:VoiceStudio:AllowedBaseHosts`, and `http` only for an exactly listed loopback host with `Lari:Providers:VoiceStudio:AllowInsecureLoopback=true` (see [VoiceStudio](../providers/voicestudio.md#operator-host-policy)); its client does not follow redirects. The WhatsApp adapter applies the same rule to its host-wide `GraphApiBaseUrl` (`Lari:Providers:WhatsApp:AllowedBaseHosts`, `AllowInsecureLoopback`; see [WhatsApp](../channels/whatsapp.md#graph-api-address-policy)); its client does not disable redirects, and the access token is only attached to requests built against the validated base address (the media download URL that Meta returns is requested as given). The keys are listed in the
[configuration reference](../providers/configuration-reference.md#operator-endpoint-policy).

### Operator policy settings

Every setting below is read from host configuration, never from a tenant, and a tenant can only narrow it. A host list accepts a comma-separated value or indexed children, and an entry matches the host and its subdomains (an IP literal, `localhost` or a `*.localhost` name only by exact entry). The details are in the linked guide.

| Area | Key (under `Lari:` unless stated) | Default | Guide |
| --- | --- | --- | --- |
| Remote MCP servers | `Runtime:Mcp:AllowedHosts` | empty: every remote server is refused | [MCP servers](../runtime/mcp-servers.md#configuration) |
| Remote MCP servers | `Runtime:Mcp:AllowInsecureLoopback` | `false` | [MCP servers](../runtime/mcp-servers.md#configuration) |
| Remote MCP servers | `Runtime:Mcp:RequestTimeoutSeconds`, `MaxResponseBytes`, `MaxEventBytes` | 30 seconds (1 to 300), 4 MiB, 4 MiB (1 KiB to 64 MiB) | [MCP servers](../runtime/mcp-servers.md#configuration) |
| Remote MCP servers (OAuth) | `Runtime:Mcp:OAuth:Enabled` | `false`: no OAuth block, routes answer 404 | [MCP servers](../runtime/mcp-servers.md#oauth-sign-in) |
| Remote MCP servers (OAuth) | `Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts`, `PublicBaseUrl`, `AllowDynamicRegistration` | empty: every flow refused; empty: no callback; `false` | [MCP servers](../runtime/mcp-servers.md#configuration) |
| Anthropic | `Providers:Anthropic:AllowedBaseHosts`, `AllowInsecureLoopback` | `api.anthropic.com`; `false` | [Operator endpoint policy](../providers/configuration-reference.md#operator-endpoint-policy) |
| OpenRouter | `Providers:OpenRouter:AllowedBaseHosts` | `openrouter.ai` | same |
| Z.AI | `Providers:ZAI:AllowedBaseHosts` | `api.z.ai` | same |
| Pollinations | `Providers:Pollinations:AllowedBaseHosts` | `gen.pollinations.ai` | same |
| ElevenLabs | `Providers:ElevenLabs:AllowedBaseHosts` | `elevenlabs.io` | same |
| OpenAI speech and image | `Providers:OpenAISpeech:AllowedBaseHosts`, `Providers:OpenAIImage:AllowedBaseHosts` | `api.openai.com` | same |
| Runway | `Providers:Runway:AllowedBaseHosts`, `DownloadHostAllowlist`, `AllowPrivateDestinations` | `api.dev.runwayml.com`; `runwayml.com` and `dnznrvs05pmza.cloudfront.net`; `false` | same |
| Google Imagen and Veo | `Providers:GoogleMedia:AllowedBaseHosts` | `googleapis.com` | same |
| Google Gemini chat, embeddings and media | `Providers:GoogleGemini:AllowedBaseHosts`, `AllowedDownloadHosts`, `AllowPrivateDestinations` | `generativelanguage.googleapis.com` for both lists; `false` | [Gemini](../providers/gemini.md#host-policy) |
| Vertex AI chat | `Providers:GoogleVertex:AllowedApiEndpoints` | `googleapis.com` | [Operator endpoint policy](../providers/configuration-reference.md#operator-endpoint-policy) |
| AWS Bedrock | `Providers:Bedrock:AllowedEndpointHosts` | `amazonaws.com`, `amazonaws.com.cn` | same |
| fal | `Providers:Fal:DownloadHostAllowlist`, `AllowPrivateDestinations` | `fal.media`; `false` | [fal](../providers/fal.md) |
| HeyGen | `Providers:HeyGen:DownloadHostAllowlist`, `AllowPrivateDestinations` | `heygen.ai`; `false` | [HeyGen](../providers/heygen.md) |
| ComfyUI | `Providers:ComfyUi:AllowedBaseUrls`, `PrivateHostNames`, `AllowedClassTypes`, `AllowedCheckpoints`, `AllowedDiffusionModels`, `AllowedTextEncoders`, `AllowedVaes`, `AllowedLoras` | none (a pinned module `BaseUrl` is allowed); none (plain http to an in-cluster name is refused until its exact name is listed); a fixed list of core node types; each model-file category empty | [ComfyUI](../providers/comfyui.md#host-policy-operator-only) |
| VoiceStudio | `Providers:VoiceStudio:AllowedBaseHosts`, `AllowInsecureLoopback` | empty: every address is refused; `false` | [VoiceStudio](../providers/voicestudio.md#operator-host-policy) |
| WhatsApp Graph API | `Providers:WhatsApp:AllowedBaseHosts`, `AllowInsecureLoopback` | `graph.facebook.com`; `false` | [WhatsApp](../channels/whatsapp.md#graph-api-address-policy) |
| Command hooks | `Runtime:Hooks:CommandHookTenants` (no `Lari:` prefix): tenants that may author and run host-command hooks; `InheritHostEnvironmentTenants`, `ScratchRoot`, `MaxConcurrentCommandsPerTenant`, `MaxCommandOutputBytes`: how a command runs | empty: none; empty (minimal environment); `lari-hooks` in the temp folder, 2, 16 MiB | [Hooks](../runtime/hooks-and-placeholders.md#authoring-hooks-through-the-admin-api) |
| CLI agents | `Runtime:CliAgents:Enabled` (no `Lari:` prefix): whether CLI agent execution exists | `false` | [CLI agents](../runtime/cli-agents.md) |

Outbound calls of managed API tools and `fetch_url_content` need no host list for public destinations: they use the connect-time address check described under [`OutboundHttpPolicy`](#outboundhttppolicy). Internal targets of API tools are the exception the operator lists in `Lari:Runtime:OutboundHttp:AllowedPrivateHosts` ([below](#internal-targets-of-api-tools)).

### Response Bounding

- `NetworkTools.FetchUrlContentAsync` (`fetch_url_content`) requests headers only (`ResponseHeadersRead`) and reads the body in 8 KB chunks up to 1 MB (`MaxResponseBytes`), then appends a truncation marker. The read is cancellable.
- `ManagedToolInvoker.ReadBoundedContentAsync` reads the response stream in 8 KB chunks up to a hard cap (4 MiB by default, `Lari:Runtime:ApiTools:MaxResponseBytes`) before decoding; a body over the cap is marked `truncated` in the result.
- `MaxLengthLimitingStream` wraps streaming response bodies in both `OpenRouterChatClient` and `ZAIChatClient`, capping total stream size at 50 MB to prevent unbounded memory growth from malformed SSE responses.

## Log and telemetry hygiene

With redaction enabled (the default), the Lari.AI logger helpers redact events before they reach the console and sinks configured through those helpers (e-mail, CPF/CNPJ, phone numbers, Authorization and cookie headers, API-key and JWT shapes, credential-named properties). Standalone Serilog sink composition does not add this redaction stage; relaxing a default requires a written justification. Loki and OTLP sink credentials are referenced by secret name and never configured inline, URLs with embedded credentials are rejected, and certificate validation is never disabled. Do not put tenant content, prompts or model output in metric tags or span attributes. See [Observability](../observability/index.md#redaction).

## Zip Bomb Guard

`ZipBombGuard` inspects the ZIP central directory and inflates each entry before parsing, enforcing both declared and observed uncompressed limits. It rejects archives with:

| Condition | Threshold |
| --- | --- |
| Entry count | > 5,000 |
| Single entry size | > 200 MiB uncompressed |
| Total size | > 500 MiB uncompressed |
| Compression ratio | > 200:1 |

Applied to `DocxParser` (always, `.docx` is ZIP-based) and by `ExcelParser` when the input has a ZIP signature (normally `.xlsx`; legacy `.xls` is OLE binary). The Excel guard detects the content signature, so renaming a ZIP archive does not bypass it. Single-file parse/upload/preview routes enforce a 25 MiB request limit. Batch RAG import allows up to 300 MiB per request and separately enforces tenant-configured file and batch limits (defaults: 25 MiB per file, 10 files). These limits bound compressed input; the guard additionally bounds archive inflation.

## Authentication Security

### Password Storage

The current `PasswordAuthenticationService` uses PBKDF2-SHA256 with a random 32-byte per-user salt and 600,000 iterations (a hash made with fewer is replaced at the next successful sign-in). That iteration count is fixed in the implementation, not bound to a host option. Passwords must be at least 10 characters, at most 256, different from the email and the username, and not in the built-in list of common passwords. Sessions end after 12 hours, or after 60 minutes without use.

### Session Tokens

Opaque, revocable bearer tokens (48 random bytes encoded as base64url), valid for 12 hours. Only a SHA-256 hash is stored in `IAuthenticationSessionStore`; `GET /api/auth/me` resolves the current profile through the authentication service rather than returning profile data embedded in the token.

### Changing the Password and the Display Name

A signed-in user changes the display name with `PATCH /api/auth/me` and the password with `POST /api/auth/me/password` ([API](../api/index.md#post-apiauthmepassword)). The password change verifies the current password first, counts wrong guesses toward the sign-in lockout under its own key (`pwd:{tenant}:{user}`), enforces the same 8-character minimum as registration and refuses a new password equal to the current one. On success every session of the user in the tenant is revoked and one fresh session is returned for the caller. The request type redacts both passwords in `ToString()`, and the audit entries (`PasswordChanged`, `PasswordChangeFailed`, `ProfileUpdated`) never contain a password. An account that signs in only through an external provider has no local password and gets `409`.

`GET` and `PUT /api/auth/me/preferences` store the display preferences of the caller only, keyed by the tenant and user claims of the session (there is no way to name another user, and an administrator has no route to read them). The document is a whitelist: eight known keys with a fixed list of values, any other key or value is refused with `400`, and the body is limited to 4 KB, so the store cannot hold a password, token or any other secret. The route writes no audit entry, because a display choice is not a security event.

### Login Attempt Lockout

`PasswordAuthenticationService` tracks failed attempts via `ILoginAttemptStore`:

- **Threshold:** 5 failed attempts for a `(tenantId, identifier)` pair.
- **Duration:** 15-minute lockout.
- **Scope:** Per tenant plus the submitted identifier, normalized by trimming and lower-casing. It is not a global account lockout; signing in with a different alias uses a different counter.
- **Reset:** Successful login resets the counter.

Implementations: `InMemoryLoginAttemptStore` (ephemeral), `MongoLoginAttemptStore` and `PostgresLoginAttemptStore` (durable, shared across instances) and `RedisLoginAttemptStore` (TTL-based auto-expiry, shared across instances). With `ConnectionStrings:Redis` the reference host uses the Redis counter for every provider and falls back to the provider's durable counter when Redis does not answer (`RedisFirstLoginAttemptStore`, metric `lari.login_attempts.fallback`).

### OAuth Security

External authentication (Google, GitHub) follows a secure handoff:

1. `GET /api/auth/external/{provider}` initiates the OAuth flow with a state parameter carrying the tenant ID.
2. `GET /api/auth/external/complete/{provider}` validates the external identity, creates or links the account, and generates a one-time code.
3. `POST /api/auth/external/exchange` exchanges the one-time code for a session token.

**Account linking policy:** Auto-linking only occurs when a pre-existing account has **no local password** (i.e., it was itself created by a previously-verified external provider). If the account has a password, authentication is refused outright, preventing account takeover via email squatting.

### Multi-Factor Authentication (TOTP)

Password logins can be strengthened with a second factor (RFC 6238 TOTP — compatible with any standard authenticator app). External provider logins (Google/GitHub) do not go through this challenge: the provider's own verification is treated as the strong factor.

- **Guesses:** wrong codes are limited per challenge (5) and per account across challenges (10), then refused for the lockout time.
- **Enrollment:** `POST /api/auth/mfa/enroll` (authenticated; `409` while MFA is enabled, disable it first) generates a secret and `otpauth://` URI for a QR code, stored as a *pending* secret (`UserAccessAccount.PendingMfaSecret`) — an abandoned enrollment never activates MFA. `POST /api/auth/mfa/enroll/confirm` with a valid code promotes it to the active secret, sets `MfaEnabled = true`, and returns 8 single-use recovery codes shown exactly once.
- **Login challenge:** when `MfaEnabled` is true, `POST /api/auth/login` returns `{ mfaRequired: true, mfaChallengeCode }` instead of a session after the password is verified. `POST /api/auth/mfa/verify` redeems the challenge with a TOTP or recovery code and issues the session. A wrong code does not consume the challenge — only a match does — so a mistyped digit doesn't force a full re-login within the challenge's 5-minute window.
- **Disable:** `POST /api/auth/mfa/disable` requires a valid TOTP or recovery code even though the caller already holds a session, so a hijacked session token alone cannot turn MFA off.
- **Secret storage:** the TOTP secret is always encrypted at rest via `ISecretEncryptionService` (AES-256) — never stored in plaintext.
- **Implementation:** `Lari.AI.Core/Identity/Authentication/Totp.cs` (self-contained RFC 6238, HMAC-SHA1/30s step/6 digits, ±1 step clock-drift tolerance, no external dependency).

### Security Audit Trail

`ISecurityAuditStore` records authentication-relevant events (login success/failure, account lockout, MFA enrollment/enable/disable, MFA challenge success/failure, recovery code use, external login linking) with implementations mirroring `IMemoryAuditStore`: `InMemorySecurityAuditStore`, `MongoSecurityAuditStore`, and `PostgresSecurityAuditStore`. Entries deliberately exclude sensitive values (passwords, TOTP codes, recovery codes, tokens) — only human-readable context. Queryable via `GET /api/admin/security-audit` (Administrator role).

## Content-Security-Policy

The API host sends no `Content-Security-Policy` header unless the operator asks for one: set `SecurityHeaders:ContentSecurityPolicy` (environment variable `SecurityHeaders__ContentSecurityPolicy`) to the whole policy on one line. It is added to every response that does not set its own policy (the sandboxed user media keeps `sandbox; default-src 'none'`). A value with a control character stops the host at startup.

A policy that fits the web console served from the same origin as the API:

```text
default-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; connect-src 'self'; base-uri 'self'; object-src 'none'
```

`img-src 'self' data:` lets the console show its own images and inline `data:` thumbnails and nothing from another site; `form-action 'self'` and `frame-ancestors 'none'` stop a form from posting away and the console from being framed; `connect-src 'self'` limits fetches, streams and WebSockets to the same origin. When the console is served from another origin than the API (`Frontend:BaseUrl`), the policy belongs on the host that serves the console, with that origin of the API added to `connect-src`. Try the policy with the browser console open before relying on it: a page that loads a font, a script or an image from another host needs that host added.

## Memory written after untrusted tool output (decision pending)

A tool result (a fetched page, a file, an MCP answer) is untrusted text, and an agent that can call `save_memory` may be induced by it to store an instruction that is read back in later runs. Two mitigations are proposed; neither is implemented, and the choice is the owner's:

1. **Approval policy.** A tenant policy that requires a person's approval for `save_memory` in a run where an untrusted tool result has already entered the conversation (per tenant, off by default). It keeps the memory tool for agents that read only trusted input and costs one approval per write after untrusted output.
2. **Host allowlist for `fetch_url_content`.** A tenant list of hosts the tool may fetch, so that untrusted pages come only from sources the operator named. It removes the largest source of untrusted text without touching the memory tool, and does not cover other tools that return untrusted content.

The two can be combined. This note changes no behaviour.

## Personal access tokens and outbound webhooks

A personal access token never carries more than its owner holds now, carries no role, expires, is stored only as a SHA-256 hash and cannot reach the account routes (password, second factor) or create tokens; see [Personal access tokens](../api/index.md#personal-access-tokens-apimetokens). Outbound webhooks send only to public https addresses: the address is checked when it is saved and the connected address is checked again at every delivery, with redirects not followed, by the same policy as the other outbound calls (see [SSRF Protection](#ssrf-protection)). Each delivery is signed with HMAC-SHA256 over the timestamp and the body, with a secret per webhook that is stored encrypted and shown once; see [Webhooks](../api/index.md#admin--webhooks-apiadminwebhooks).

## Memory Graph Data

With `Memory:Graph:Enabled` on, a chat model reads each saved memory and the derived entities and relations are stored per user in the graph storage module. This is personal data of the same class as the memory itself, and is handled that way:

- **Isolation.** Every query and every node key carries the tenant and the user. A user reads their own graph; the graph, the memories and the export of another user need `lari.memories.read_all`, which is separate from `lari.memories.manage_all` (it reads, it cannot delete), and each such view is written to the security audit trail with who, whom, the mode and the filter names, never the values.
- **Erasure.** A relation stores a short verbatim quote of its memory as evidence. Deleting the memory removes its nodes, edges, quotes and extraction job; deleting all memories of a user removes the user's whole graph; an hourly reconciliation finishes a delete the graph store could not take. Failed and dead extraction jobs hold ids and error codes only and are purged after 7 days.
- **Prompt injection.** The memory text is untrusted input to the extraction model. The model's answer is parsed strictly against a closed vocabulary, every item must carry a quote the code finds verbatim in the memory, relation types must fit their entities, and a second call can only remove relations, so an injected instruction can at worst produce fewer facts, never an unlisted type, a fact with no source text or an action.
- **Logs and metrics.** They carry ids, counts and error codes only, never memory text, quotes, entity names or model answers. The graph never uses a key of its own: the chat client comes from the provider module of the tenant.

## Tenant Isolation

### Data Isolation

Every store operation is scoped to the authenticated user's tenant:

- `IAgentRegistry.ListAsync(tenantId)` filters server-side to exclude other tenants' private agents.
- `IChatSessionStore.UpsertAsync` (in memory, MongoDB and PostgreSQL) validates the existing record's `TenantId` before replacing, preventing cross-tenant overwrites.
- `IIntegrationCatalogStore` provides tenant-scoped `FindApiToolByExposedNameAsync` and `FindMcpServerByToolNameAsync` lookups that never materialize another tenant's record (including credentials in headers).
- `IUserAccessStore.AnyAsync(tenantId)` scopes bootstrap checks per tenant.

### Cross-Tenant Prevention

- Controllers and the SignalR hub re-validate `record.TenantId == callerTenant` after every fetch.
- A principal without a tenant claim never falls back to a `default` tenant: every tenant-scoped controller (administration, runs, sessions, approvals, memories, uploads, modules, status, usage and secrets) carries `[RequireTenantClaim]`, which answers `401` before any action runs; the SignalR run hub refuses the call and usage attribution opens no scope. The sign-in, external sign-in and tenant-switching controllers run before a tenant is chosen, the tenant catalogue and the integrations controller check the claim in their own code, and the pricing routes are host-wide. A test fails when a new controller has neither the attribute nor a stated reason.
- Tool invocation contexts carry the authenticated tenant; managed tools resolve only among tenant-visible tools.
- Unassigned runs (empty `UserId`) require `lari.runs.manage_all` to act on, preventing privilege escalation.
- With `BudgetContainment: Gateway` a CLI attempt reaches its provider only through a per-attempt metering gateway on `127.0.0.1`: the CLI holds a random per-attempt token instead of the provider key, and the real key and upstream URL stay in the host process. The gateway checks the token in constant time before reading a body, forwards only the model endpoints of the provider family, bounds the body size and concurrency, and refuses calls that do not fit the attempt's token allowance. See [CLI agents, Metering gateway](../runtime/cli-agents.md#metering-gateway).
- CLI artifact downloads (`GET /api/lari/runs/{runId}/artifacts/{fileId}`) are decided by the run's access rule and by a record written by the runtime for that run, never by a file id supplied by the caller: another user, another tenant or a file id that was not recorded for the run is `404`. Responses are always `text/plain` attachments with `nosniff`, so a stored file is never rendered as a page, and collection never follows links and accepts only text within the profile's limits.
- A run that names a chat session owned by another user is refused (`Unauthorized`) for every execution kind, not only CLI agents. A session id with no stored session record stays allowed.

### Distribution claim replay

Distributed calls carry a short-lived HMAC tenant claim bound to one target. Each claim is accepted once: the nonce is registered under the target name until the claim's expiry plus a clock-skew allowance (`Modules:distribution-grpc:ClaimClockSkewSeconds`, default 5). With the default `ClaimReplayStore=memory` this holds within one process only, so a second replica or a restart accepts a still-valid captured claim again. With `shared` and a shared store (Redis via `AddLariRedisClaimReplayStore`) it holds across replicas and restarts, and it fails closed: when the store is down the call is refused with `Unavailable`, the handler does not run, and an audit entry is written. Startup fails when `shared` is configured without a shared store. See [Distributed execution](../distribution/index.md#transport-and-security).

## Tool Authorization

### Tool exposure and delegated-agent access

Tool metadata and tool execution are separate security decisions. The runtime
supports `Runtime:Tools:ExposureMode=Always`, `PermittedOnly` and `Deferred`
(`Deferred` filters like `PermittedOnly`). `Always`
keeps tenant/module-visible tools in the model metadata for compatibility, but
the authorization check is repeated immediately before execution; a denied
call returns a deterministic tool-result text and the implementation is not
invoked. `PermittedOnly` filters the metadata using the same authorization
service before the model request is sent.

The default authorization service checks only the live descriptor's
`RequiredRoles` (the names of the built-in profiles the user holds) and
`RequiredPermissions`: any one required role matches, while all listed
permissions must match. An active profile is required when either
list is non-empty, and `Administrator` bypasses those descriptor requirements.
A descriptor with neither list is allowed without a profile. The generic
runtime does not impose `lari.tools.execute` globally on every tool; tool
authors and hosts must declare the permissions they need. Risk-based approval
is a separate gate and does not itself add a `ToolsPrivileged` permission check
to invocation.

Delegated agents follow the same requesting-user access check. In
`PermittedOnly`, an agent requiring a role or profile that the requester does
not have is not advertised to the parent agent. In `Always`, it may be
advertised, but the runtime re-checks access before creating the child run and
denies the delegation without starting it. Tenant and enabled-agent checks
apply in both modes.

The default agent access policy always requires the agent to be enabled and
visible in the caller's tenant. With no `RequiredRoles` or `RequiredProfiles`,
it allows the agent without loading a user profile. Otherwise the caller needs
an active profile; at least one required role and at least one required profile
must match within their respective lists, and `Administrator` bypasses those
agent-level requirements.

### Arguments shown to an approver

A person who decides a tool call sees the redacted arguments, not only a short summary: the `ApprovalRequested` event, `GET /api/lari/approvals/pending` and the pending background actions carry an `arguments` object in the shape the tool receives. Sensitive field names are masked at any depth, credentials inside text are replaced, values and the whole object are size-capped and a cut is flagged (see [the execution loop](../runtime/execution-loop.md)). They are returned only inside the scope that may decide the call (the run's owner or a tenant administrator, never another tenant), and are never written to logs or telemetry. A tool whose arguments are secret as a whole sets `HideApprovalArguments` and shows the summary only.

### Approving your own privileged request

The person who asked for a privileged call normally cannot approve it, and is told that another person has to (`requiresAnotherPerson` in the approval lists). One exception covers a tenant with a single approver. It applies only when all of these hold:

- the person is the only active user of the tenant with `lari.tools.privileged`, and holds it;
- an [authenticator (TOTP)](#multi-factor-authentication-totp) is enrolled on the account;
- the tenant does not require a second person (`Lari:ToolApprovals:SecondPersonTenants`);
- the decision is taken by a person signed in, not with a personal access token.

The person types a fresh code and a reason, on the To approve screen, on the chat card or for a background action. A code works once; five wrong codes lock this step for 15 minutes. Approvals and wrong codes are audited. `GET` `sole-approver` on the approvals inbox tells a client whether the signed-in person qualifies.

### Previews before deciding

A host or module can register an `IApprovalPreviewSource` for its tools. It shows the approver what a call would make or touch (subject, brand, version, script, length), read from the store under the reader's own access rules, never from the model. The chat card, the approvals screen and approval by reply use it. No approval is decided blind: a request with no preview that names its target only by id has to be opened before it can be approved.

### Risk Levels

| Risk | Approval Required | Description |
| --- | --- | --- |
| `ReadOnly` | No | Read-only operations |
| `Write` | No | Side effects, non-destructive |
| `Destructive` | **Yes** (by default) | File deletion, data removal |
| `Privileged` | **Yes** | Elevated operations |

### Authorization Flow

1. Runtime resolves the `ToolDescriptor` via `IToolRegistry.GetDescriptorAsync(name, tenantId)`. When no descriptor resolves (the tool is not registered, or its module is not enabled for the tenant) the call is denied with reason `tool_descriptor_unavailable` and never reaches the invoker; the descriptor saved on the agent is used only for names no registry knows.
2. `ILariAuthorizationService.AuthorizeToolAsync` checks required roles and permissions.
3. If `RequiresApproval == true` or `Risk >= ToolRisk.Destructive`, the run pauses in `WaitingForApproval`.
4. An authorized user approves or rejects via the API or SignalR.
5. Approval decisions are keyed by `(RunId, CallId)` and consumed on use (not replayable).
6. Missing required parameters are detected before authorization, avoiding unnecessary approval round-trips.

### Permission Model

Access comes from access profiles: a user holds up to 10 per tenant and the effective permissions are their union (no deny). The four built-in profiles are code (`administrator`, `developer`, `operator`, `viewer`); custom profiles are per tenant. The effective access is resolved on every request from the stores, never from the stored copy on the account, and the token carries it as the claims `lari:profile` (one per profile), `lari:permission` and the role of each built-in profile held. Each controller action is guarded by a policy named after one permission (`[Authorize(Policy = LariPermissions.X)]`); a failure answers `403` with `{ "message", "code": "permission_required", "permission" }`. The two host policies (`TenantCatalogManage`, `HostPricingManage`) need the host-level `lari.tenants.manage` claim, which lives on the membership and which no profile can hold; `lari.platform.view` is the other host-level permission.

**Cached access.** With Redis the effective access is cached for at most 30 s (Redis) and 5 s (in process) and invalidated through a per-tenant epoch when a profile, a membership, an account or the default profiles change. Cached values carry an HMAC derived from `LARI_ENCRYPTION_KEY`, so writing to Redis does not grant anything; a Redis failure makes the stores answer and never allows a request on its own. The default tolerates a short window after a lost invalidation message (5 s) or a double fault (30 s); `Lari:Access:Cache:Strict` closes it. Without Redis the cache is in the process only (`Mode` `auto` selects it): a change is seen at once by the instance that made it and, on any other instance, **after at most `Lari:Access:Cache:L1TtlSeconds` (5 s by default, never more than 30 s)**; a host running several instances without Redis should set `Strict=true` or `Mode=off`. See [Persistence](../persistence/index.md#access-cache-redis).

The permissions and their routes are listed in the [administration guide](../administration/index.md#permission-model). Highlights:

- `lari.runs.execute` runs agents and chat; `lari.runs.read_all` lists every user's runs (each list is audited as `RunHistoryListed`); `lari.runs.manage_all` approves, rejects, resumes, cancels and subscribes to runs owned by someone else and acts on unassigned runs; `lari.memories.manage_all` reads and deletes other users' memories; `lari.media.manage_all` lists and deletes other users' media (never their content), each use audited.
- `lari.tools.execute` is used by tools that declare it in `RequiredPermissions`; it is not a global requirement on every tool call. `lari.tools.privileged` is used by tools that declare it and is required to approve a call whose live descriptor has `Risk == Privileged` through the API or hub (an `administrator` has it too). An unresolved descriptor is also treated as privileged for approval. Rejecting a call does not need the permission. The built-in tools that read the workspace, the host or the network (`read_file`, `grep_search`, `find_in_file`, `get_file_info`, `list_directory`, `fetch_url_content`, `get_system_information`, `get_environment_variable`) require `lari.tools.execute`, which `Viewer` does not hold, and so do the workspace operations of a CLI agent (`workspace_read_file`, `workspace_list_dir`, `workspace_write_file`, `workspace_run_command`; `workspace_write_file` and `workspace_run_command` also require `lari.tools.files.write`); a tool an administrator registers (managed API or MCP) requires what its record lists, which is `lari.tools.execute` unless other permissions were chosen: opening it to every caller, chat-only users included, takes an explicit empty list (`noPermissionRequired` on the record), and a tool stored with an empty list by an earlier version reads as requiring `lari.tools.execute`; `lari.tools.files.write` and `lari.tools.files.manage` additionally gate the tools that change files.
- Admin areas have a permission each: `lari.profiles.manage`, `lari.agents.manage`, `lari.system.configure`, `lari.knowledge.manage`, `lari.integrations.manage`, `lari.audit.read`, `lari.billing.manage`, `lari.usage.read`, `lari.secrets.manage`, `lari.channels.manage` and `lari.status.view`.
- `lari.tenants.manage` and `lari.platform.view` are host-level and can be handed on only by a caller that already holds them.

### Preventing privilege escalation

The routes that change access check the change against the caller's own effective permissions (`AccessGrantRules`): a profile can be assigned, put in the registration defaults or created and edited only when every permission in it is one the caller holds (`403 grant_not_allowed`), a caller cannot edit or delete a profile stronger than themselves (`403 profile_more_powerful`), change their own access (`400 cannot_change_own_access`) or remove the last active administrator (`409 last_administrator`, serialized with a per-tenant semaphore and, when the host registers `IDistributedLockService`, a distributed lock). A tenant administrator therefore cannot create an account with `lari.tenants.manage` and use it to change another tenant's prices or manage tenants. An `administrator` may also grant tool-defined permissions, except those a module declares grant-restricted: those can be granted only by a caller who holds them (`403 grant_not_allowed`, `reason: "restricted_grant"`; editing or deleting a profile that contains one is `403 profile_more_powerful`), and the built-in `administrator` profile never contains one. This restricts granting only: a module must guard its own endpoints with `LariModuleAccessPolicy.HasExplicitPermission` to keep an administrator out, and the tool-authorization path (`DefaultAuthorizationService`) no longer lets the administrator shortcut cover a restricted id: a tool that requires a grant-restricted permission passes only for a user whose profiles list it explicitly (the permission catalogue of the tenant says which ids are restricted). A change that would leave a restricted permission without an active holder is refused with `409 last_restricted_holder`: unassigning or deactivating its last holder, or removing the permission from the profile that carries its last holder. Self-registration and external sign-in never hand out `administrator` or a host-level permission. The request types are closed: an unknown member such as `roles` is a `400`. Refusals and changes are audited (`AccessGrantRefused`, with a `reason` of `not_held` or `restricted_grant` (and `AccessProfileCreated` and `AccessProfileUpdated` list the grant-restricted ids that were granted); `UserAccessChanged`, `AccessProfileCreated`, `AccessProfileUpdated`, `AccessProfileDeleted`). Details: [Granting access](../administration/index.md#granting-access-delegated-administration).

**Secrets reachable through an integration.** Managing integrations (`lari.integrations.manage`) or the system (`lari.system.configure`) does not by itself let the holder read a tenant secret, but pointing an integration that carries a secret at an endpoint they choose does: the secret is sent there when the integration is called. So `lari.secrets.manage` is also required to (1) bind an existing secret to an API tool or MCP server (authentication from a secret, a secret environment variable, the OAuth client secret), (2) change where an API tool or MCP server that carries a secret connects (endpoint, URL, command, arguments, working directory, environment), (3) test an API tool or discover the tools of an MCP server that carries a secret, and (4) change the endpoint or base URL parameter of a provider module that has credentials (`PUT /api/admin/modules/{name}/parameters/{parameterName}`). The refusal is `403 permission_required` naming `lari.secrets.manage`. Integration work that involves no secret, clearing a binding and editing a tool without changing its secret or endpoint stay possible with the integration permission alone. A `${{secret:key}}` placeholder counts as such a secret: saving an API tool or MCP server whose endpoint, header, body, command, arguments, working directory or environment holds one (new, or with a changed destination) needs `lari.secrets.manage`, as does changing the endpoint of a tool that still stores a raw credential header, and saving an agent system prompt or a catalogue prompt that holds a new or edited reference (the model receives the value).

**Live connections.** A SignalR run subscription is re-authorized like the connection: when the access of a tenant changes (here or on another replica) every subscription is re-checked, and one whose user no longer holds `lari.runs.manage_all` (and is not the owner of the run) ends with "Run not found or access denied." Without the access cache (`Mode=off`) the same check runs every 30 seconds while a subscription exists, and a long subscription re-checks itself every 50 events.

**Replicated hosts.** With `Lari:Deployment:MultiReplica=true` the host refuses to start when the access cache resolves to the in-process mode (`Lari:Access:Cache:Mode=process`): it does not reach the other replicas, so a revoked access would stay valid there until its entry expires. Use `auto` or `redis` with `ConnectionStrings:Redis`, or `off`. If the shared cache layer is flushed or restored and answers with an older epoch than one already seen, the host logs a warning, counts it (`lari.access.cache.epoch_regressions`), bumps the epoch once and answers from the stores meanwhile.

**Data-protection key ring.** `Lari:DataProtection:KeysPath` persists the key ring that protects the short-lived external sign-in cookies. When `LARI_ENCRYPTION_KEY` is set the keys are encrypted at rest (AES-256-GCM under a key derived from it with HKDF-SHA256); keys written before the key was configured are still read. Without it the keys stay unencrypted on the volume and the host logs a warning at start.

**Access data from before access profiles.** There is no migration. At start the host looks for memberships with roles or non-host-level permissions and no profile ids, and for settings with default roles or permissions and no default profile ids (MongoDB and PostgreSQL), and refuses to start with a message that says to recreate that data or to install clean. `Lari:Access:AllowLegacyData=true` lets it start anyway with a critical log line; those users hold no access until an administrator assigns profiles. See [Operations](../operations/index.md#access-data-from-before-access-profiles).

### Large tool output and temporary files

After a tool invocation returns, the runtime counts logical lines in the
returned text. Exactly 200 lines remains inline; 201 or more lines is written
as UTF-8 below `.lari-temp/tool-output/` in the configured file-tools working
directory. The model receives a relative path and can use the sandboxed
`read_file` tool with a line range instead of receiving a second copy of the
output. Tenant, run and tool-call components are opaque safe segments and the
materializer verifies that the final path remains below its temporary root.

Temporary outputs are retained for 24 hours by default and swept by a hosted
cleanup service. The retention period is configurable through
`Runtime:Tools:OutputRetentionHours` (values below one hour are normalized to
one hour). Cleanup failures are logged without exposing file contents. If a
write fails, the result contains an explicit materialization error and a
bounded fallback excerpt.

## Secrets and Encrypted Storage

`ISecretStore` holds tenant-scoped secrets (API keys, credentials, private tokens) encrypted at rest with AES-256-GCM (unique nonce per value, 16-byte authentication tag; the primary key comes from host configuration, `LARI_ENCRYPTION_KEY`, never from the catalog itself). Secrets are referenced — never embedded — via `${{secret:key}}` placeholders in admin-authored templates (API tool headers/body/endpoint, MCP server command/arguments/working directory/environment variables), resolved late by `IPlaceholderTextSubstitutionService` at invocation time. `SecretsAdminController.ListSecrets` returns only keys and metadata, never raw values.

`LARI_ENCRYPTION_KEY` is required — the process fails to start (rather than falling back to a default) if it is missing, shorter than 32 characters, or equal to the known development placeholder value. The reference Helm chart auto-generates a random key on first `helm install` and persists it in a dedicated Secret for reuse across upgrades (`helm/l4ri-app/templates/api-secret.yaml`); see that file's comments before rotating the key manually, since rotating it after data exists makes every previously encrypted value undecryptable.

Encryption uses AES-GCM (authenticated, tamper-evident). Values written before that change (AES-CBC, no authentication tag) remain readable through a legacy decrypt path distinguished by IV/nonce length, and are transparently re-encrypted under AES-GCM the next time they are written — there is no separate bulk re-encryption job.

Encryption is versioned (`AesEncryptionService`). New values are written with a key derived by HKDF-SHA256 from `LARI_ENCRYPTION_KEY` (info `lari-secret-v2`) and carry the nonce as `v3:{keyId}:` followed by the base64 nonce, where the key id is a short hash of the key; the prefix contains no `.`, so the stored shape `iv.encryptedValue` of module parameters still splits on its first `.`. Values with a `v2:` prefix, or none (AES-GCM and AES-CBC written before versioning, keyed by one SHA-256 of the configured string), stay readable and are upgraded the next time they are saved. Hosts or tools that decode the nonce as plain base64 must strip the prefix first. To rotate the key, list the retired one in `LARI_ENCRYPTION_PREVIOUS_KEYS` and re-encrypt the stored values: see [Rotating the encryption key](../operations/index.md#rotating-the-encryption-key). `ISecretEncryptionService` is unchanged, and no key, nonce with its ciphertext or decrypted value is ever logged.

Module parameters marked secret fail closed: a stored value that cannot be decrypted, or that is plaintext, is refused with an error naming the module and parameter (never the value), is counted by the `lari.secrets.refused` metric, and is never sent to a provider. `ModuleSecretMigration.ReencryptPlaintextAsync` encrypts existing plaintext values once; `Secrets:AllowPlaintextSecrets` (default `false`) is a temporary opt-in for hosts that still hold plaintext. See [Modules](../modules/index.md).

Implementations: `InMemorySecretStore`/`AesEncryptionService` (`Lari.AI.Runtime`), `MongoSecretStore` (`Lari.AI.Persistence.MongoDB`).

### MCP Server Environment Variables

`McpServerRecord.EnvironmentVariables` is the sanctioned channel for handing an MCP server credentials: values are applied to the child process's environment (`StdioMcpClient` → `ProcessStartInfo.Environment`), not embedded in `Command`/`Arguments`, which end up as OS process command-line arguments — visible to any other process on the host via process listings. `ManagedToolInvoker.InvokeMcpAsync` and `DefaultIntegrationManagementService.DiscoverMcpToolsAsync` both substitute placeholders in `EnvironmentVariables` (and `Command`/`Arguments`/`WorkingDirectory`) before launching the server, so a secret reference resolves consistently whether the server is being invoked or just discovered.

A stdio MCP server does not inherit the host's environment. `StdioMcpClient` clears the child's environment and copies back only an allowlist: `PATH`, `HOME`, `TMPDIR`, `TEMP`, `TMP` and `LANG`, plus `SystemRoot`, `PATHEXT`, `ComSpec` and `USERPROFILE` on Windows. The configured `EnvironmentVariables` are then applied on top, so the host's encryption key, connection strings and provider keys never reach the server. A host that needs another variable (for example a proxy setting) passes its own list through the `inheritedVariables` constructor parameter; there is no configuration key for it.

### MCP tool schemas

The input schema an MCP server reports for a tool is shown to the model unchanged (`ToolDescriptor.InputSchemaJson` carries
the server's JSON text, so nested objects, enums and array items survive). It is third-party text that reaches the prompt,
so review a discovered tool before enabling it (`McpToolPolicy_CanBeEnabledAfterDiscoveryReview`). A stored schema that is
not a JSON object is ignored and the flat parameters are used instead; it is never repaired.

### MCP session pooling

`McpSessionPool` keeps a started MCP client (a stdio process or a remote session) between calls instead of launching a process for every call. A session is
keyed by `(tenant, server id, launch fingerprint)`. The fingerprint is a SHA-256 of the command, arguments, working directory
and sorted environment after placeholder substitution, so a rotated secret or an edited command starts a new process, and the
tenant is part of the key because the process holds that tenant's secrets in its environment. A session serves one call at a
time, is disposed after 5 idle minutes (the pool keeps at most 32), and is disposed at once when a call fails or times out.
The allowlist check and placeholder substitution still run on every call. Pooling is on by default (`AddLariCoreToolingServices`
registers the pool); a host that wants a process per call registers `ManagedToolInvoker` itself without a pool. A server that
is disabled or deleted in the catalog is refused before a session is rented, and its idle session is released by the idle
timeout.

Remote sessions (`http`, `sse`) are pooled the same way. Their fingerprint is a hash of transport, URL and how the credential is chosen (authentication type, secret key and header name), not of the secret value, which is read for every request.

### Remote MCP servers

A tenant can register an MCP server by URL (`http`, the Streamable HTTP transport, or `sse`, the earlier HTTP with SSE). The tenant supplies a URL inside the set the host operator allows; it never widens that set. The policy is `McpEndpointPolicy`, built from `Lari:Runtime:Mcp` in host configuration (see the [MCP guide](../runtime/mcp-servers.md#configuration) for every key). It denies by default:

- **Allowed hosts.** `Lari:Runtime:Mcp:AllowedHosts` lists the hosts a URL may use (exact name or subdomain, with the same matching as the provider endpoint policy: an IP literal, `localhost` or a `*.localhost` name matches only an exact entry). Empty means no remote MCP server can be saved or called.
- **https.** The URL must be an absolute `https` URL without user info, query or fragment. `http` is accepted only for a loopback host that is also listed by its exact name, and only when `Lari:Runtime:Mcp:AllowInsecureLoopback` is `true` (local servers, tests). Credentials belong in the server's authentication, never in the URL.
- **No private networks.** Besides the host list, the connection itself is checked: the HTTP handler resolves the name and refuses a private, link-local (including the cloud metadata address), carrier-grade NAT, documentation, multicast or reserved address, and a loopback address unless the loopback opt-in above applies to that exact host. The check is made on the address connected to, so a name that resolves to a private address, or changes its answer between checks, is refused. The ambient proxy is ignored. These are the ranges `OutboundHttpPolicy.IsBlockedAddress` refuses for API tools.
- **No redirects.** The handler never follows one, and a redirect answer is an error. The credential is therefore never replayed against a host the server named.
- **Legacy `endpoint` event.** The address a `sse` server announces for messages is resolved against the stream's address, must have the same scheme, host and port, must have no user info or fragment, and must pass the same policy before anything is posted to it. Otherwise the connection ends and nothing is sent to it.
- **Credential order.** A client cannot be created for an address the policy rejects, every request is built against an address that passed it, and the credential header is resolved from the secret store only after that check. A rejected host therefore never receives the header; a test with fake servers asserts that a rejected host, a redirect target and an announced endpoint on another origin see no request.
- **Bounds.** A request has a deadline, an answer a size cap, and a server-sent event a size cap (`RequestTimeoutSeconds`, `MaxResponseBytes`, `MaxEventBytes`); a longer line is refused while it is read, not after it is buffered. Cancellation stops a request, and nothing is retried in a loop (see the [reconnect rules](../runtime/mcp-servers.md#reconnect-rules)).
- **Authentication.** A header from a tenant secret: `Bearer` or an `ApiKey` header. Basic is not offered for MCP servers; OAuth is a separate, opt-in sign-in (see [OAuth sign-in](#oauth-sign-in-of-remote-mcp-servers)). The value is resolved per request, kept nowhere else, and removed from error text (`OutboundHttp.SafeText`) before it is stored as the server's last error. The definition, the admin responses, the logs and the audit carry the key of the secret only.
- **Definition checks.** The admin API validates the URL against the policy when a server is saved (`400` naming `Lari:Runtime:Mcp:AllowedHosts`), and the policy runs again on every discovery and tool call, so a record changed behind the API is still judged.

Server output is third-party data: a tool's schema and result reach the model as for any other MCP server (see [MCP tool schemas](#mcp-tool-schemas)), which is why discovered tools start disabled and approval-required.

### OAuth sign-in of remote MCP servers

The sign-in that lets a remote MCP server use a token from a browser authorization (flow and keys in the [MCP guide](../runtime/mcp-servers.md#oauth-sign-in)) is off unless the operator sets `Lari:Runtime:Mcp:OAuth:Enabled`; with it off an OAuth block is refused and every route answers `404`. The guarantees:

- **Operator policy, deny by default.** Every authorization server address (metadata, authorization, token, registration, revocation) goes through a `McpEndpointPolicy` built over `Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts`, which is empty by default: `https` only, a loopback `http` host only with `AllowInsecureLoopback` and an exact entry, no redirect followed, the ambient proxy ignored, and the connected address checked against private, link-local and reserved ranges. A metadata address on the MCP server's own origin uses the MCP policy. A tenant never widens either list.
- **Metadata is verified, not trusted.** The protected resource metadata must name the configured URL, the authorization server metadata must name the issuer it was requested for, and PKCE with `S256` must be advertised; otherwise the sign-in stops before the browser is sent anywhere. `response_type=code`, the `S256` challenge and `resource` (RFC 8707) are always sent. A dynamic client is registered only when `AllowDynamicRegistration` is on.
- **The callback is bound.** The `state` is random and stored as a hash; the attempt (with the sealed PKCE verifier) is consumed once, atomically, even when two replicas receive the callback; it must be completed by the same administrator, in the same tenant, within `AttemptLifetimeMinutes`, and when the response carries `iss` (or the server requires it, RFC 9207) it must be the issuer the attempt started with. The callback address is the operator's `PublicBaseUrl`, never taken from a request; the callback is an authenticated administrator API call made by the console page, so a forged link without the administrator's session does nothing. The page removes the code and state from the address bar at once.
- **Roles and tenants.** Preview, authorize, callback and disconnect need the administrator role and act inside the tenant of the session; another tenant's server answers `404`. A viewer cannot start or finish a sign-in.
- **Tokens are one sealed secret.** The access and refresh token are one JSON tenant secret under the reserved key `mcp-oauth/<serverId>/<subject>` (client secret of a dynamic client: `mcp-oauth-client/<serverId>`), encrypted like every secret. Both prefixes are hidden from the secrets list, rejected when saved, not nameable in a definition and not resolvable through a `${{secret:…}}` placeholder, so no user, agent or placeholder can read or overwrite them. The connection record, the definition, the admin responses, the logs, the audit and the metrics carry no token, code, state, verifier or client secret; the status shows the issuer host, not the address; error text from the authorization server is reduced to a short code.
- **The token goes to its resource only.** It is attached to requests to the MCP server it was issued for (`resource`), after the address passed the policy, and to no other origin; a change of URL, transport or authentication deletes it. A pooled session carries the connection id, which changes on every authorization, so a session of an earlier grant is never reused.
- **Refresh is safe under concurrency.** A distributed lock (and a local semaphore) serializes refreshes per connection, the stored token is read again after the lock, and a fencing number in the stored document stops an older refresh from overwriting a newer token; a refresh the authorization server refuses sets the status to needs authorization and is audited once, while transient failures change nothing and wait 15 seconds. With no distributed lock service the guarantee holds inside one process only.
- **Audit.** Start, connected, authorization failed, re-authorization required, disconnected and client registered are security audit entries without secrets; a routine refresh is a metric (`lari.mcp.oauth.refresh`, by outcome and reason, no server label).
- **Revocation is best effort.** Disconnect and delete ask the authorization server to revoke (RFC 7009) with a short timeout and delete the local token whatever the answer; a token the provider keeps alive until it expires is a provider property, not something this host can guarantee.
- **Consent scope.** One connection per server is shared by the tenant: an administrator's consent applies to every run of the tenant that uses the server's enabled tools. Review tool risk and approval as for any MCP server.

### MCP error results

`IMcpClient.CallToolAsync` returns the server's `isError` flag next to the content. A tool that failed on the server is an error result for the model (`ErrorCode = tool_error`), not a success that merely contains an error message. Only a JSON `true` counts; any other value of `isError` is read as a success.

## API Tool Header and MCP Environment Variable Masking

`ApiToolHeaderMasking` masks sensitive header values (e.g., `Authorization: Bearer sk-...`) in all admin API responses; `McpEnvironmentVariableMasking` does the same for `McpServerRecord.EnvironmentVariables`. Both retain a 4-character trailing hint (`••••••••cdef`) for recognizability.

When an admin edits a tool or MCP server without touching a masked value, `ReconcileMaskedHeaders`/`McpEnvironmentVariableMasking.ReconcileMasked` detect that the value matches its own mask and restore the original stored value, preventing silent secret overwrite.

### Secret references for API tools and MCP servers

A credential of an API tool or an MCP server is stored as a reference to a tenant secret, not as a value.

- **API tools.** `ApiToolRecord.Authentication` (`None`, `Bearer`, `ApiKey` with a header name, `Basic` with a user name) holds the key of a secret. `ManagedToolInvoker` reads it for the execution tenant through `IntegrationSecrets` when it builds the request, adds the header and keeps the value nowhere else. The management service refuses a reference to a secret that does not exist for the tenant (`400`). A secret that contains line breaks is refused at call time, because a header cannot carry them.
- **MCP servers.** `McpServerRecord.SecretEnvironmentVariables` maps an environment variable name to a secret key. The value is resolved when the process is started (tool calls and discovery) and given to the child process only; the session pool key is a hash, so a rotated secret starts a new process. `McpServerRecord.Transport` is `stdio`, `http` or `sse`. A remote server (`http`, `sse`) holds a `Url` and an `Authentication` (`Bearer` or `ApiKey` with the key of a secret) instead of a command and environment; the value is read for every request. See [Remote MCP servers](#remote-mcp-servers).
- **No value in responses, events or logs.** Definitions and admin responses carry the key only. Errors name the key (`The secret 'x' referenced by this integration does not exist for the tenant.`), never a value; a decryption failure drops the inner exception. Plain MCP environment values keep the masking described above.
- **Migration of earlier definitions.** `IntegrationCredentialMigrator` moves a credential that an older definition kept as a header value or an environment value into a secret the first time the definition is read (admin listing, discovery, update or call). The secret key is deterministic (`tool-<id>-<header>`, `mcp-<id>-<variable>`); an existing secret is never overwritten (the same value is reused, a different value keeps its secret and a suffixed key is used); a per-definition lock and the no-overwrite rule make concurrent callers and restarts converge on one result. On failure the definition is unchanged and flagged (`CredentialMigrationFailed`). Each outcome is written to the security audit (`IntegrationCredentialMigrated`, `IntegrationCredentialMigrationFailed`) with the tool or server name, header or variable name and secret key, never the value. Detection is by name (`ApiToolHeaderMasking.IsRawCredentialHeader`, `McpEnvironmentVariableMasking.IsCredentialName`); a credential under an unrecognised name stays where it is and can be moved by hand in the console.

`${{secret:key}}` placeholders in templates keep working; the structured authentication is the supported way to hand a credential to a tool.

### Plaintext Secret Rejection

`PlaintextSecretDetector` (`Lari.AI.Core`) denylists recognizable credential formats — OpenAI-style `sk-...`, AWS `AKIA...`, Google `AIza...`, GitHub (`gh[pousr]_...`) and Slack (`xox[baprs]-...`) tokens, JWTs — and rejects any API tool or MCP server field containing one instead of a `${{secret:key}}` reference. `DefaultIntegrationManagementService.ValidateApiTool`/`ValidateMcpServerAsync` run it over `EndpointTemplate`/`BodyTemplate`/`Headers` and `Command`/`Arguments`/`EnvironmentVariables` respectively, on every create/update, before persistence. Masked values on update (e.g. `sk-1234••••cdef`) don't match the patterns, so editing without touching a secret never trips the check.

**Known limitation:** this is a denylist of recognized formats, not a schema-level guarantee — an unrecognized secret shape can still slip through. Host-level provider credentials (`OPENROUTER_API_KEY`, `ZAI_API_KEY`, `GOOGLE_PROJECT_ID`, AWS credentials) are read directly from `IConfiguration`/environment variables at process startup, outside `ISecretStore` — a distinct, host-bootstrap concern rather than per-tenant catalog data.

## Filesystem Access Control

`FileSystemTools.GetValidatedPath` confines every file operation to the configured working directory. A prefix-only string check would wrongly accept a sibling directory sharing a name prefix (`sandbox` vs. `sandbox-evil`) or fail to catch an absolute/cross-drive path (`Path.Combine` discards the working directory entirely when the supplied path is rooted); instead, validation computes `Path.GetRelativePath(workingDirectory, fullPath)` and rejects it whenever the result starts with `..` or is itself rooted, which catches relative traversal, sibling-prefix collisions, and absolute/cross-drive escapes uniformly.

`grep_search` does not pass `includePattern` through `GetValidatedPath`. It does not need to: `EnumerateMatchingFiles` enumerates only the files below the working directory (`Directory.EnumerateFiles` with `AttributesToSkip = FileAttributes.ReparsePoint`, so symbolic links and junctions are neither read nor followed) and matches each relative path against the glob in memory, so a pattern such as `../x` simply matches nothing.

## Sensitive Environment Variable Blocking

`SystemTools.get_environment_variable` is `ToolRisk.Privileged` and needs human approval for every call, and it applies two further checks. A name must be in an allowlist (`SystemTools.DefaultEnvironmentVariableAllowlist`: `PATH`, `TZ`, `LANG`, `LC_ALL`, `TERM`, `OS`, `PROCESSOR_ARCHITECTURE`, `ASPNETCORE_ENVIRONMENT`, `DOTNET_ENVIRONMENT`; a host can pass its own list to the `SystemTools` constructor), and a name containing a fragment commonly used for secrets (`KEY`, `SECRET`, `PASSWORD`, `PWD`, `TOKEN`, `CREDENTIAL`, `CONNECTIONSTRING`, `CONN_STRING`, `CERT`, `PRIVATE`, `AUTH` — case-insensitive) is refused even if it is listed. Without this, any agent — including one steered by prompt injection — could read the host process's environment by name, including `LARI_ENCRYPTION_KEY` (the key protecting every tenant's secrets) and every provider API key. Source: `Lari/Lari.AI.Runtime/Tools/BuiltIn/SystemTools.cs` (lines 12 to 85).

## Run Cancellation

`POST /api/lari/runs/{runId}/cancel` requests cooperative cancellation of an active run, authorized identically to approvals (the run's owner, or an Administrator). Because the API instance handling the request is not necessarily the one processing the run, cancellation is signaled through a durable `IRunCancellationStore` (in-memory for single-node deployments, Redis-backed for distributed ones) that the owning orchestrator polls, rather than a local `CancellationToken` alone. A run waiting for approval has no owner polling the store, so the endpoint ends it directly through the runtime.

## CRLF Injection Prevention

`ManagedToolInvoker` rejects runtime-substituted header values containing `\r` or `\n` before they reach `TryAddWithoutValidation`, preventing HTTP header injection via tool arguments.

## Stream Size Limits

- `MaxLengthLimitingStream` caps streaming response bodies at 50 MB in both provider clients.
- Single-file parse/upload/preview endpoints enforce `[RequestSizeLimit(25 MiB)]`; batch RAG import has a 300 MiB request limit plus per-file and batch-count settings.
- `ManagedToolInvoker.ReadBoundedContentAsync` reads API tool responses in bounded chunks up to 4 MiB by default (`Lari:Runtime:ApiTools:MaxResponseBytes`).
- `StdioMcpClient` reads a server's output in bounded lines: a line longer than 8 MB (8,388,608 characters) fails every pending request with a message containing "exceeded" and stops the server process. Writes are serialised and honour the caller's cancellation token, so a server that stops reading its input cannot block a call past its timeout. Diagnostics (a server that exits on its own, a line it writes to its standard error) go to the supplied `ILogger` at warning level, or to the host's standard error when no logger is supplied; the end of the output stream that follows the client's own `Dispose` is expected and is not reported (it is a debug entry on the logger, nothing on standard error).

## Concurrency Safety

- `InMemoryRunStore` uses `ConcurrentDictionary` and `ConcurrentQueue` for thread-safe operations.
- `InMemoryToolRegistry` uses `ConcurrentDictionary` for concurrent tool registrations.
- `StdioMcpClient._pendingRequests` uses `ConcurrentDictionary` for safe JSON-RPC correlation.
- Approval decisions are consumed atomically via `TryRemove`, preventing cross-run replay.
- Run workers are fenced: every acquisition of a run lease draws a growing fencing token (`IDistributedLockHandle.FencingToken`), and the run store, event bus and checkpoint store refuse the writes (event publication, checkpoints, heartbeat, terminal transition) of a worker whose token is lower than one they have seen. A worker that was frozen past its lease and wakes up therefore cannot overwrite the run of the worker that replaced it; it loses its `RunOwnership` and stops. See [Run fencing](../runtime/execution-loop.md#run-fencing).

## Error Handling

- `FileUploadController` distinguishes known validation exceptions (returning `400`) from unexpected errors (returning generic `500` with server-side logging).
- `AgentRunHub` and `ApprovalsController` wrap background `Task.Run` bodies in try/catch with structured `ILogger` logging.
- Provider error messages are truncated to 2,000 characters to prevent information leakage.
