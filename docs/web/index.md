← [Documentation home](../README.md)

# Web host documentation

This area documents the reusable ASP.NET Core and HTTP integration surface of `Lari.AI.Extensions.Web`: the generic controllers, the SignalR run hub, the bearer authentication handler, health probes and rate-limit policies. To call agents from Claude Code, Claude Desktop or another runtime, see [agents over MCP and A2A](agent-protocols.md). Start with the [host API guide](host-api.md) for service registration, authentication ownership, middleware, routes and operational boundaries. The request and response reference for every route is the [API reference](../api/index.md).

## Purpose and boundary

`Lari.AI.Extensions.Web` is an opt-in composition layer over Core, Runtime and Storage. It supplies 51 controllers under `Lari/Lari.AI.Extensions.Web/Controllers/`, the `AgentRunHub` (`/hubs/lari/runs`), `LariBearerAuthenticationHandler`, the `TenantCatalogManage` authorization policy, `ModuleNotEnabledExceptionHandler`, the generic rate-limit policies and the health and status mappers. It does not supply authentication policy beyond the bearer handler, durable stores, CORS, product routes or the frontend. The community reference host `Lari/Lari.AI.Api` composes it with in-memory defaults; the [Api README](../../Lari/Lari.AI.Api/README.md) lists its limits.

Not included: routes for image, video, speech or voice generation ([Core: Generation](../core/generation.md) is a host-side contract), product-specific administration, and any tenant-resolution policy beyond reading the `LariClaimTypes.TenantId` claim.

## Package ownership

| Concern | Owner |
| --- | --- |
| Controllers, hub, handler, policies, health and rate-limit mappers | `Lari.AI.Extensions.Web` |
| Contracts the controllers call (`IAgentRegistry`, `IRunStore`, `IBudgetService`, ...) | [Core](../core/index.md) |
| Default service implementations, tool and run orchestration | [Runtime](../runtime/index.md) |
| Authentication scheme choice, CORS, HTTPS, durable stores, OAuth credentials, encryption key | The host |

## Execution flow

```mermaid
sequenceDiagram
    participant Client
    participant Host as ASP.NET Core host
    participant Auth as LariBearerAuthenticationHandler
    participant Ctl as Controller or hub
    participant Svc as Core ports (Runtime or adapter implementation)
    Client->>Host: HTTP request or SignalR connect (Bearer token)
    Host->>Auth: validate token with ILariAuthenticationService
    Auth-->>Host: claims (user, tenant, roles, permissions)
    Host->>Host: authorization policy, then rate limiter
    Host->>Ctl: route
    Ctl->>Svc: tenant-scoped call
    Svc-->>Ctl: result or exception
    Ctl-->>Client: JSON, ProblemDetails, 403 for a disabled module, 429 when limited
```

`UseLariWebApi()` orders exception handling, CORS, optional HTTPS redirection, authentication, authorization and rate limiting, then maps the controllers, `/api/lari/status`, `/hubs/lari/runs` and the `/health*` probes. `AddLariCoreAuthorization()` also installs a fallback policy that requires an authenticated user, so any route without an explicit `[AllowAnonymous]` rejects anonymous callers.

## Registration

```csharp
builder.Services.AddLariWebApi();              // controllers, run hub, health checks, ProblemDetails, module-gate handler
builder.Services.AddLariCoreAuthentication(builder.Configuration);   // bearer handler, auth service, Google/GitHub when configured
builder.Services.AddLariCoreAuthorization();   // fallback policy and TenantCatalogManage
builder.Services.AddLariCoreRateLimiting(builder.Configuration);   // lari-auth, lari-runs, lari-fileupload, lari-rag-description
var app = builder.Build();
app.UseLariWebApi();
```

The full list of services each controller needs is in the [host API guide](host-api.md#register-generic-api-controllers).

## Configuration

| Key | Default | Scope | Secret | Effect |
| --- | --- | --- | --- | --- |
| `Authentication:TenantBootstrapAllowlist` | unset: any tenant id may bootstrap | Host | No | Comma-separated tenant ids allowed for first-administrator creation (`AuthController.IsTenantBootstrapAllowed`) |
| `Authentication:Google:ClientId`, `Authentication:Google:ClientSecret` | unset: provider not registered | Host | `ClientSecret` | Google OAuth credentials (read by `LariExternalAuthentication.AddLariExternalProviders`) |
| `Authentication:GitHub:ClientId`, `Authentication:GitHub:ClientSecret` | unset: provider not registered | Host | `ClientSecret` | GitHub OAuth credentials |
| `Frontend:BaseUrl` | `http://localhost:3000` (also set by the reference host) | Host | No | Trusted frontend origin for the OAuth redirect (`#oauthCode=` and `?oauthError=`) and, in the reference host, the CORS origin |
| `Integrations:Mcp:AllowedCommands` | empty: no MCP process may start | Host | No | Allowlist read by `McpCommandAllowlist` |
| `Lari:Runtime:Mcp:AllowedHosts` | empty: no remote MCP server | Host | No | Hosts a tenant's `http` or `sse` MCP server URL may use (exact name or subdomain; comma-separated or indexed). An IP literal, `localhost` or `*.localhost` needs an exact entry. See [MCP servers](../runtime/mcp-servers.md#configuration) |
| `Lari:Runtime:Mcp:AllowInsecureLoopback` | `false` | Host | No | Accepts `http` and a loopback connection for a loopback host that is also listed by its exact name |
| `Lari:Runtime:Mcp:RequestTimeoutSeconds` | `30` (1 to 300) | Host | No | Time one remote MCP request may take |
| `Lari:Runtime:Mcp:MaxResponseBytes`, `Lari:Runtime:Mcp:MaxEventBytes` | 4 MiB each | Host | No | Largest answer to one remote MCP request, and largest single server-sent event |
| `Lari:Runtime:Mcp:OAuth:Enabled` (Compose: `LARI_MCP_OAUTH_ENABLED` in the state file, Helm: `api.config.mcp.oauth.enabled`) | `false` | Host | No | Lets an administrator connect a remote MCP server through a browser sign-in (OAuth). Off: no OAuth block can be saved and the OAuth routes answer `404`. Helm refuses to render when it is true without `api.config.mcp.allowedHosts`, `allowedAuthorizationServerHosts` and `publicBaseUrl` |
| `Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts` (Compose: `LARI_MCP_OAUTH_ALLOWED_HOSTS`, Helm: `api.config.mcp.oauth.allowedAuthorizationServerHosts`) | empty: nothing | Host | No | Hosts the authorization server endpoints (metadata, authorization, token, registration, revocation) may use (exact name or subdomain; comma-separated or indexed). Empty with the switch on refuses every flow |
| `Lari:Runtime:Mcp:OAuth:PublicBaseUrl` (Compose: `LARI_MCP_OAUTH_PUBLIC_BASE_URL`, Helm: `api.config.mcp.oauth.publicBaseUrl`) | empty | Host | No | The `https` address users reach the web console at (`http` only for localhost or a loopback address); the callback is `{PublicBaseUrl}/oauth/mcp/callback`. Never derived from a request. Required when the switch is on |
| `Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration` (Compose: `LARI_MCP_OAUTH_ALLOW_DYNAMIC_REGISTRATION`, Helm: `api.config.mcp.oauth.allowDynamicRegistration`) | `false` | Host | No | Whether a dynamic client registration request (RFC 7591) may be sent to an authorization server |
| `Lari:Runtime:Mcp:OAuth:AttemptLifetimeMinutes` (Compose: `LARI_MCP_OAUTH_ATTEMPT_LIFETIME_MINUTES`, Helm: `api.config.mcp.oauth.attemptLifetimeMinutes`) | `10` (1 to 30) | Host | No | Validity of a sign-in attempt |
| `Lari:Runtime:Mcp:OAuth:RefreshSkewSeconds` (Compose: `LARI_MCP_OAUTH_REFRESH_SKEW_SECONDS`, Helm: `api.config.mcp.oauth.refreshSkewSeconds`) | `60` (0 to 600) | Host | No | How many seconds before expiry an access token is refreshed |
| `Lari:Runtime:BackgroundActions:*` | see below | Host | No | Background (detached) tool actions: `ExecutorEnabled` (`true`), `PendingExpiry` (`7.00:00:00`, 1 minute to 365 days), `ResultRetention` (`30.00:00:00`, 1 hour to 3650 days), `PollInterval` (`00:00:02`), `MaxConcurrency` (`4`, 1 to 64), `LeaseDuration` (`00:01:00`), `ExecutionTimeout` (`00:10:00`), `MaxAttempts` (`3`), `RetryBackoff` (`00:00:10`), `SweepInterval` (`00:00:30`), `MaxResultCharacters` (`8000`), `MaxPendingPerUser` (`100`), `MaxActivePerUser` (`50`), `MaxActivePerTenant` (`200`), `MaxConcurrencyPerTenant` (`4`). A value out of range stops the host at startup. Every key, range and meaning is in [Background tools](../runtime/background-tools.md#configuration) |
| `Runtime:Tools:ExposureMode` | `PermittedOnly` | Host | No | See [built-in tools](../runtime/built-in-tools.md#configuration) |
| `Runtime:Hooks:CommandHookTenants` | empty: no tenant | Host | No | Array of tenant ids that may author (`403` otherwise) and run command hooks (`BashCommand`, `Script`) through `/api/admin/agents`; also needs a `HookCommandAllowlist` registered in DI. See [hooks](../runtime/hooks-and-placeholders.md#authoring-hooks-through-the-admin-api) |
| `LARI_ENCRYPTION_KEY` | none: start-up fails | Host | Yes | Key for tenant secrets and MFA secrets |

Rate limits come from `Lari:RateLimiting:*` when the host calls `AddLariCoreRateLimiting(configuration)`, as the reference host does: `Enabled` (`true`), `Store` (`process` or `redis`), `Runs:PermitPerMinute` (`30`), `Auth:PermitPerMinute` (`10`), `MemoryGraph:PermitPerMinute` (`120`) and `MemoryGraphWrite:PermitPerMinute` (`6`). The upload limits (10 per minute) and the RAG description limit (5 per minute) are code constants. The method's optional callback adds further policies to the same `RateLimiterOptions`.

## Security, limits and failures

- **Tenant boundary.** Controllers read the tenant from the claim; the fallbacks and the consequences are listed in the [host API guide](host-api.md#authentication-tenant-and-rate-limit-ownership).
- **Request limits.** Single-file upload, preview and parse routes accept 25 MiB, batch RAG import 300 MiB.
- **Failure shape.** Validation errors are `400` with `{ "message" }`, a disabled module is `403` (problem details), a rate-limited call is `429` with `Retry-After`, an unregistered store answers `404`, `501` or `503` depending on the route.
- **Unreadable documents.** A file the parsers cannot read (including a ZIP-guard rejection) answers `400` with `{ "code": "document_malformed", "message": "..." }` on the parse, RAG upload, RAG preview and RAG import routes (see the [API reference](../api/index.md#rag-document-upload-errors)).

## Verification status

`Lari.AI.Extensions.Web.Tests` and `Lari.AI.Api.Tests` cover controller authorization (`ApiControllerAuthorizationContractTests` reflects over the controllers and their authorization attributes) and the bootstrap journey (`CoreApiBootstrapJourneyTests`). No test drives the OAuth flow against Google or GitHub, and no test runs a multi-replica deployment.

## Related documentation

- [Host API guide](host-api.md) and [API reference](../api/index.md)
- [Administration and authorization](../administration/index.md) and [Security](../security/index.md)
- [Modules and provider configuration](../modules/index.md)
- [Frontend and chat](../frontend/index.md)
- [Package inventory](../packages/index.md)
