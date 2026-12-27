← [Runtime](index.md) · [Documentation home](../README.md)

# MCP servers

A tenant administrator can register a Model Context Protocol (MCP) server and let agents call its tools. Lari.AI reaches a server over one of three transports, discovers its tools, and keeps every discovered tool disabled, privileged and approval-required until an administrator has reviewed it. This page describes what each transport does on the wire, what the host operator must allow, how credentials are handled, and what happens when a connection fails.

## Transports

| Transport | Reaches the server by | Needs | Operator allowance |
| --- | --- | --- | --- |
| `stdio` | Starting a local process without a shell and speaking MCP on its standard input and output | `command` (and optionally arguments, a working directory and environment variables) | The executable is listed in `Integrations:Mcp:AllowedCommands` |
| `http` | MCP Streamable HTTP: JSON-RPC messages are posted to one endpoint | `url`, and optionally an authentication | The host is listed in `Lari:Runtime:Mcp:AllowedHosts` |
| `sse` | The earlier HTTP with SSE transport: a GET stream announces the address that messages are posted to | `url`, and optionally an authentication | The host is listed in `Lari:Runtime:Mcp:AllowedHosts` |

Saving a `stdio` server whose command is not on that list is refused with `400`, because the host would never start it; a command written with a placeholder is checked when it is used, and a server that left the list can still be saved disabled with the command unchanged. A server saved before the transport existed is `stdio`. A remote server (`http` or `sse`) is reached by URL and takes no command, arguments, working directory or environment variables; saving one with them is rejected with `400`. A `stdio` server takes no URL or authentication.

Remote servers are off until the operator turns them on: with an empty `Lari:Runtime:Mcp:AllowedHosts` no remote server can be saved or called. The rules are in [Remote MCP servers](../security/index.md#remote-mcp-servers) and the keys are in the [configuration table](#configuration).

## Streamable HTTP (`http`)

1. `initialize` is posted to the URL with `Accept: application/json, text/event-stream`. The client asks for protocol version `2025-06-18`; the answer names the version the server chose, and the client accepts `2025-11-25`, `2025-06-18`, `2025-03-26` or `2024-11-05`. Any other answer fails the connection.
2. If the answer carries an `Mcp-Session-Id` header, the session id is sent on every later request. Every request after `initialize` also carries `MCP-Protocol-Version` with the version the server chose. A session id that is not visible ASCII, or longer than 512 characters, is refused.
3. `notifications/initialized` is posted (the server answers `202`).
4. Each request (`tools/list`, `tools/call`, `ping`, `resources/list`, `resources/read`) is posted as JSON. The server answers with a JSON body or with a `text/event-stream` that ends with the response to that request. Notifications and unrelated events in the stream are skipped. A request the server sends inside the stream is answered (an empty result to `ping`, "method not found" to anything else) so the server does not wait for it.
5. When the client is disposed (after a call without pooling, when a pooled session is retired, or at shutdown) it sends `DELETE` with the session id. A server that answers `405` or is gone is ignored: the session expires on its own.

The optional GET stream for messages the server starts on its own is not opened, and an interrupted event stream is not resumed with `Last-Event-ID`.

## HTTP with SSE (`sse`)

1. The client opens the URL with a GET (`Accept: text/event-stream`) and keeps the stream open.
2. The server's first meaningful event is `endpoint`; its data is the address messages are posted to, often relative with a query string (`/messages?session=abc`). The client resolves it against the stream's address, and it must keep the same scheme, host and port and pass the same operator policy as the configured URL. An announced address on another origin, with user info or with a fragment ends the connection before anything is posted to it. Later `endpoint` events are ignored.
3. `initialize` (protocol version `2024-11-05`), then `notifications/initialized`, are posted to that address. Each answer arrives on the stream as a `message` event and is matched to its request by id. The POST itself is answered `2xx` with no body that matters.
4. Closing the client cancels the stream.

## Authentication

A remote server may send one header taken from a tenant secret, as an API tool does. There are two types:

| Type | Header |
| --- | --- |
| `Bearer` | `Authorization: Bearer <secret>` |
| `ApiKey` | `<headerName>: <secret>` |

`Basic` is not available for MCP servers. A server that needs a token obtained through a browser sign-in uses the separate [OAuth sign-in](#oauth-sign-in) below. The definition holds the key of the secret only (`authentication.secretKey`); the value is read from the secret store for the execution tenant at the moment each request is sent, so a rotated secret is used by the next request. The header name of an API key must be a valid header name and cannot be one the transport sets itself (`Host`, `Content-Length`, `Content-Type`, `Transfer-Encoding`, `Connection`, `Accept`, `Cache-Control`, `Mcp-Session-Id`, `MCP-Protocol-Version`, `Last-Event-ID`).

The header is attached only after the address of that request passed the operator policy, and is sent to no other address: a redirect is not followed, and an `endpoint` event on another origin is not used. Error text from the server is shortened and has the secret and the header value removed before it is stored as the server's last error or returned. A secret that does not exist, cannot be decrypted or contains a line break fails the request with a message that names the key only.

## OAuth sign-in

A remote server (`http` or `sse`) can ask for a token obtained through a browser sign-in, as in the MCP authorization specification (2025-11-25). The sign-in is off by default: nothing below exists until the operator sets `Lari:Runtime:Mcp:OAuth:Enabled` (see [configuration](#configuration)). With the switch off, an OAuth block in a definition is refused (`400`) and every OAuth route answers `404`.

**Definition.** A server carries an optional `oauth` block, `{ "clientId", "clientSecretKey", "scopes" }`, beside (not inside) `authentication`: a server uses either OAuth or a bearer or API key header, never both, and `stdio` servers have no OAuth. `clientId` is optional: without one the host registers a client dynamically (RFC 7591) when the operator allows it and the authorization server offers it; with one, the server uses that pre-registered client and `clientSecretKey` names a tenant secret holding its client secret. `scopes` is optional and replaces the scopes the server asks for. The definition never holds a token, a code or a client secret.

**Connect (Integrations, MCP servers: Connect, Reconnect, Disconnect).**

1. *Review.* `POST …/oauth/preview` discovers the sign-in without sending the browser anywhere and shows the server, the issuer host, the scopes, how the client is registered and the callback address. Discovery follows the MCP server's `401` challenge (`WWW-Authenticate: Bearer resource_metadata=…`) to the protected resource metadata (RFC 9728, the path variant, then the root), picks an authorization server from it and reads its metadata (RFC 8414, then OpenID Connect discovery). A server whose metadata names a different resource or issuer, or that does not advertise PKCE with `S256`, is refused.
2. *Authorize.* `POST …/oauth/authorize` registers the client if needed, stores one single-use attempt (an unguessable `state` kept as a hash, the PKCE verifier sealed with the secret encryption service, a validity of `AttemptLifetimeMinutes`) and returns the authorization address. The request carries `response_type=code`, the client id, the fixed callback address, `state`, the PKCE `S256` challenge, the scopes and `resource` (RFC 8707: the canonical URL of the MCP server). The console opens it in the browser.
3. *Callback.* The authorization server sends the browser to `{PublicBaseUrl}/oauth/mcp/callback`, a console page that posts what it received to `POST /api/admin/integrations/mcp-servers/oauth/callback` (or `…/{id}/oauth/callback`) with the administrator's own session. The attempt is consumed before anything else is checked, so a callback works once; it must come from the administrator who started the attempt, in the same tenant, within the validity, with the issuer (`iss`, RFC 9207) the attempt started with. The code is then exchanged with the verifier; the tokens are stored and the page shows the result. The page clears the code and the state from the browser address at once.
4. *Disconnect.* `POST …/oauth/disconnect` asks the authorization server to revoke the tokens (RFC 7009, best effort: a failure does not stop the disconnect) and deletes them. Deleting the server, or changing its URL, transport or authentication, does the same.

**Where the tokens live.** The access and the refresh token are one JSON document in the tenant secret store, sealed like every secret, under the reserved key `mcp-oauth/<serverId>/<subject>`; the client secret of a dynamically registered client is under `mcp-oauth-client/<serverId>`. Both prefixes are reserved: they are hidden from the secrets list, cannot be saved or named in a definition, and cannot be resolved through a `${{secret:…}}` placeholder. The connection record beside the definition (status, issuer, scopes, expiry, the key of the secret, who connected and when) holds no token. The subject is the tenant for a shared connection, and a hash of the user id when each user has their own (see [who signs in](#who-signs-in-the-tenant-or-each-user)).

**Using the token.** The token is attached to requests to that MCP server only, as `Authorization: Bearer`, after the address passed the operator policy; it is not sent to another origin, and never to the authorization server. It is refreshed before it expires (`RefreshSkewSeconds`) and once more when the server answers `401`, then the request is repeated once. Concurrent calls, and several replicas, refresh once: a distributed lock plus a re-read of the stored token, with a fencing number in the stored document. A refresh the authorization server refuses (`invalid_grant`) or an access token that expired with no refresh token sets the status to *needs authorization*, writes one audit entry and makes tool calls fail with a message that names the server (an administrator reconnects it); a network or `5xx` failure changes nothing and is not retried before 15 seconds. A `403` with `insufficient_scope` records the scopes the server asked for and sets the same status: reconnect with those scopes. A routine refresh is the metric `lari.mcp.oauth.refresh`, not an audit entry.

### Who signs in: the tenant or each user

`oauth.connectionMode` chooses it per server, and the console offers it as *Connection* in the server form.

- **`tenant` (default).** An administrator connects once and every run of the tenant uses that account.
- **`user`.** Each user connects their own account under *Connected accounts* in Preferences, through `/api/me/mcp-connections`. That needs a signed-in session of the tenant (not a personal access token) and no integration permission. Those routes list only enabled per-user servers, use the scopes the administrator saved, and reach only the caller's own connection. A tool call uses the token of the user of the run and no other: a run without a user, or of a user who has not connected, fails with a message that asks for the connection. Pooled sessions are kept per user.

Discovery on a per-user server runs with the account of the administrator who asks for it, so that administrator connects first; the discovered tools and their policy are the same for every user. The *Disconnect* of the admin screen removes the administrator's own connection only. A dynamically registered client is registered once per server and shared by its users. Deleting the server, or changing its connection mode, URL, transport, authentication or any other OAuth setting, revokes (best effort) and deletes the token of every connection; a save that does not name `connectionMode` keeps it. A user who is deactivated keeps their stored token (nothing runs as them), until the server is deleted or changed.

**Dynamic registration.** At most one client is registered per server per minute, also across replicas that share a durable `IMcpOAuthStore`. When the authorization server answers the registration with `registration_client_uri` and `registration_access_token` (RFC 7592) on its own address, the host keeps them (the token as a reserved tenant secret) and deletes the client there, best effort, when it drops the registration: a new registration replaces it (unless a user connection still uses the old client), a confidential client is disconnected, or the server is deleted or reconfigured. Without them the client stays registered at the authorization server; delete it there.

**Audit.** Start, connected, authorization failed, re-authorization required, disconnected and client registered are security audit entries (`McpOAuth…`); the detail names the server, the issuer host and the scopes, never a token, a code, a state or the query of an address. The same actions are listed in the security audit screen.

**Safety rules.** Every address the sign-in uses (metadata, authorization, token, registration, revocation) must be `https`, on a host in `AllowedAuthorizationServerHosts` (empty by default: every flow is refused), must not resolve to a private, link-local or reserved address, and is not redirected. A loopback `http` authorization server is accepted only with `AllowInsecureLoopback` and an exact entry. The callback address is the operator's `PublicBaseUrl`, never derived from a request. The console never shows a token, and the status shows the issuer host, not the address.

**Limits.** The client ID metadata document is served by the API at `{PublicBaseUrl}/.well-known/lari-mcp-client.json`: when `PublicBaseUrl` is the console, its proxy or ingress must send that path to the API. The test suites exercise sign-in against a local fake authorization server only; validate your provider before relying on it. A host without a distributed lock service refreshes safely inside one process only. The fencing number protects a stored token from an older refresh, but a lock service that issues no fencing token leaves a short window between two replicas; run one replica or a real lock service.

## Limits, timeouts and failures

| Limit | Default | Setting |
| --- | --- | --- |
| Time one request may take (headers and body, or the wait for the matching event) | 30 seconds | `Lari:Runtime:Mcp:RequestTimeoutSeconds` (1 to 300) |
| Largest answer to one request (a JSON body, or the whole event stream that answers a POST) | 4 MiB | `Lari:Runtime:Mcp:MaxResponseBytes` |
| Largest single server-sent event (all its lines) | 4 MiB | `Lari:Runtime:Mcp:MaxEventBytes` |

A tool call as a whole also stops at the managed-tool call timeout (60 seconds by default), and a discovery at 30 seconds; the caller's cancellation stops a request at once. An event line is read as bytes and refused as soon as it passes the bound, so a server that never ends a line cannot make the host buffer without limit. A server that is slow, too large, unreachable, redirects, answers an error status (`401` and `403` are reported as a rejected credential) or breaks the protocol fails the request with a message that names the server, never its address or a credential.

### Reconnect rules

Nothing is retried in a loop.

- **`http`, session expired.** When the server answers `404` to a request that carried a session, the client runs `initialize` again and repeats that one request, once. A second `404` fails the request.
- **`sse`, stream ended before a request.** When the stream has ended while the client was idle, the client opens a new stream and repeats the handshake, once, before sending the request.
- **Stream ended or timeout while a request waits.** The request fails and is not repeated, because a tool call may already have run on the server.
- **Pooled sessions.** A session whose call failed is disposed, so the next call starts a new one.

## Sessions and pooling

Remote sessions are pooled like `stdio` ones by `McpSessionPool`, keyed by tenant, server, a hash of transport, URL and how the credential is chosen (the value of the secret is not part of it) and, for a per-user OAuth server, the user. The HTTP client of remote servers is shared and keeps no cookies. A session serves one call at a time, is released after five idle minutes and is disposed at once when a call fails or times out. A host that registers `ManagedToolInvoker` without a pool opens a client for every call.

## Caller identity on shared servers

One MCP server process can serve many tenants and users, because the pool keeps one session per tenant and server (and per user for a per-user OAuth server) and
the process does not have to be started per caller. To let such a server tell its callers apart, set
`SendCallerIdentity` on the server definition (off by default, because a server that does not expect it may reject
unknown members). A server with the option on receives the identity in the `_meta` member of every `tools/call` request,
under the key `lari.ai/identity`:

```json
{ "name": "echo", "arguments": {}, "_meta": { "lari.ai/identity": {
  "tenantId": "tenant-a", "userId": "user-9", "runId": "...", "rootRunId": "...", "sessionId": "...", "toolUseId": "...",
  "approvalGranted": true, "approvedBy": "analyst-2" } } }
```

`approvalGranted` and `approvedBy` are present only for a call that a person approved. `userId` is who asked for the run
and `approvedBy` is who approved the call: a server that records an approval must use `approvedBy` and never `userId`.

The identity carries ids and the approval only: never a secret, a token or a credential. Empty values are left out. A server with the
option off receives no `_meta`. An update that does not set the option keeps the stored value.

A server written in C# reads the identity with `McpCallIdentity.FromMeta(params["_meta"])` (package `Lari.AI.Core`); it
returns `null` when the caller sent none. The server must still authorize with its own data: the identity says who the
call is for, and it is only as trustworthy as the host that launched the connection.

## Discovery and review

`POST /api/admin/integrations/mcp-servers/{id}/discover` initializes a client, lists the tools and stores them. The address is checked against the operator policy first. Tools new to the server are disabled, privileged and approval-required until reviewed; changing the transport, the URL or the authentication invalidates the previous discovery. Discovering again keeps the enablement, risk, approval, permissions and activity label an administrator set on a tool that is still listed. Saving a tool (`PUT ./tools/{name}`) without an `annotation` keeps its stored label; only an empty or blank `annotation` clears it.

## Configuration

Read from host configuration; a tenant never supplies these.

| Key | Default | Effect |
| --- | --- | --- |
| `Lari:Runtime:Mcp:AllowedHosts` (Compose: `LARI_MCP_ALLOWED_HOSTS` in the state file, Helm: `api.config.mcp.allowedHosts`) | empty: no remote server | Hosts a remote URL may use: the exact name or a subdomain (comma-separated, or indexed children). An IP literal, `localhost` or a `*.localhost` name matches only an exact entry |
| `Lari:Runtime:Mcp:AllowInsecureLoopback` (Compose: `LARI_MCP_ALLOW_INSECURE_LOOPBACK`) | `false` | Accepts `http`, and a connection to a loopback address, for a loopback host that is also listed by its exact name |
| `Lari:Runtime:Mcp:RequestTimeoutSeconds` | `30` | See the table above |
| `Lari:Runtime:Mcp:MaxResponseBytes` | `4194304` | See the table above |
| `Lari:Runtime:Mcp:MaxEventBytes` | `4194304` | See the table above |
| `Lari:Runtime:Mcp:MaxListPages` | `100` | Most pages one `tools/list` or `resources/list` follows through `nextCursor`; when the server still has more, the rest is not listed and a warning is logged |
| `Integrations:Mcp:AllowedCommands` | empty: no process | Executables a `stdio` server may start |
| `Lari:Runtime:Mcp:OAuth:Enabled` (Compose: `LARI_MCP_OAUTH_ENABLED`, Helm: `api.config.mcp.oauth.enabled`) | `false` | Master switch of the [OAuth sign-in](#oauth-sign-in); off: an OAuth block is refused and the routes answer `404` |
| `Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts` (Compose: `LARI_MCP_OAUTH_ALLOWED_HOSTS`, Helm: `api.config.mcp.oauth.allowedAuthorizationServerHosts`) | empty: every flow refused | Hosts the authorization server endpoints may use (exact or subdomain; an IP literal, `localhost` or `*.localhost` only by an exact entry) |
| `Lari:Runtime:Mcp:OAuth:PublicBaseUrl` (Compose: `LARI_MCP_OAUTH_PUBLIC_BASE_URL`, Helm: `api.config.mcp.oauth.publicBaseUrl`) | empty: no flow | The address people reach the console at (`https`, or `http` on a loopback host); the callback is `{PublicBaseUrl}/oauth/mcp/callback`. Never derived from a request |
| `Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration` (Compose: `LARI_MCP_OAUTH_ALLOW_DYNAMIC_REGISTRATION`, Helm: `api.config.mcp.oauth.allowDynamicRegistration`) | `false` | Lets the host register a client (RFC 7591); otherwise a server needs a pre-registered `clientId` |
| `Lari:Runtime:Mcp:OAuth:AllowClientMetadataDocument` | `false` | Offers the address of the metadata document the host serves as the client id when the authorization server supports it; needs an `https` `PublicBaseUrl` |
| `Lari:Runtime:Mcp:OAuth:AttemptLifetimeMinutes` | `10` | How long an authorization attempt stays valid (1 to 30) |
| `Lari:Runtime:Mcp:OAuth:RefreshSkewSeconds` | `60` | How long before expiry a token is refreshed (0 to 600) |

A value outside its range keeps the default. The first three keys are read by `McpRemoteOptions.Read` into the `McpRemoteClientFactory` that `AddLariCoreToolingServices` and `AddLariCoreIntegrationManagementServices` register; a host that builds `ManagedToolInvoker` or `DefaultIntegrationManagementService` itself passes its own `McpRemoteClientFactory`, and without one a remote server is refused.

## Admin API

See [MCP servers in the API reference](../api/index.md#mcp-servers). A definition that fails validation is `400` with `{ "message" }`: unknown transport, a remote server without a URL, a command or environment on a remote server, a URL on a `stdio` server, a URL the policy rejects (the message names `Lari:Runtime:Mcp:AllowedHosts`), `Basic` authentication, a missing header name, or a secret that does not exist.

## Troubleshooting

| Symptom | Cause |
| --- | --- |
| "Remote MCP servers are not enabled on this host" | `Lari:Runtime:Mcp:AllowedHosts` is empty |
| "The MCP server host '…' is not in Lari:Runtime:Mcp:AllowedHosts" | List the host (or its parent domain) |
| "The MCP server URL must use https" | Use https, or for a local server list the loopback host by its exact name and set `AllowInsecureLoopback` |
| "resolves to a disallowed network address" | The name resolves to a private, link-local, reserved or (without the opt-in) loopback address |
| "answered with a redirect, which is not followed" | Configure the final address |
| "rejected the request (HTTP 401)" | The secret is wrong or expired; update it in Secrets |
| "did not announce its message endpoint" (`sse`) | The URL is not the event stream of a legacy server, or the server never sends `endpoint` |
| "announced a message endpoint on a different origin" (`sse`) | The server points to another host, port or scheme; it is not followed |
| "OAuth sign-in for MCP servers is not enabled on this host" | The operator has not set `Lari:Runtime:Mcp:OAuth:Enabled` |
| "names no authorization server this host accepts" | The authorization server host is not in `Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts` (or is not `https`, or resolves to a private address) |
| "does not advertise PKCE with S256" | The authorization server cannot be used: the host never signs in without PKCE |
| "Enter the client id of a client registered with it" | Dynamic registration is off (`AllowDynamicRegistration`) or not offered; register a client with the provider and enter its client id on the server |
| "The sign-in attempt was not found" | The attempt was already used, replaced by a newer Connect, or expired; Connect again |
| "must be completed by the administrator who started it" | Another account finished the callback; the attempt is spent, Connect again |
| "needs to be authorized again" | The refresh was refused, the token expired with no refresh token, or the server asked for more scope; Reconnect |
| A redirect URI error at the provider | `PublicBaseUrl` plus `/oauth/mcp/callback` must be registered with the provider (a dynamic client registers it itself) |

## Related documentation

- [Remote MCP servers](../security/index.md#remote-mcp-servers) — the operator policy and its guarantees
- [Managed API tools and MCP servers](../rag/index.md#managed-mcp-servers) and [DI registration](di-and-tool-discovery.md)
- [Host API guide](../web/host-api.md#managed-api-tools-and-mcp-servers) — registration in a host
