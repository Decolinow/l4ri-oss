← [Channels](index.md) · [Documentation home](../README.md)

# gRPC channel

`Lari.AI.Channels.Grpc` exposes agent execution and endpoint discovery over gRPC. Module id: `grpc`. A caller authenticates with a per-tenant service token, names a registered endpoint and receives the run result as one response or as a stream of events. The host owns tokens, TLS, the agents that may be run and any endpoint beyond the built-in one. This channel is not the Distribution transport; see [Distribution](../distribution/index.md) for worker placement. The parent page is [Channel packages](index.md).

## Capabilities

Service `lari.channels.grpc.v1.GrpcChannel` (`Lari.AI.Channels.Grpc/Protos/grpc_channel.proto`):

| RPC | Purpose |
| --- | --- |
| `Execute` | Run an endpoint and return `GrpcExecuteResponse` (`status`, `output`, `error_message`, `run_id`). |
| `ExecuteStream` | Run an endpoint and stream `GrpcStreamEvent`: `meta`, `output_delta`, `result`, plus the full-fidelity `agent_event` (event id, type, sequence, run, root and parent run ids, agent name, tenant, session, `data_json`). Refused with `FAILED_PRECONDITION` (`streaming_disabled`) when `EnableStreaming` is false or the endpoint does not stream. |
| `ListEndpoints` | List registered endpoints (name, description, unary and streaming support). |
| `GetEndpointMetadata` | Describe one endpoint by name. |

The built-in endpoint is `ExecuteAgent` (`ExecuteAgentEndpoint`). Its request `payload` is a JSON object `{ "agentId": "<uuid>", "input": "<text>" }`; `conversation_key` is required, `session_key` and `correlation_id` are optional (a correlation id is generated when empty), and `metadata` is a string map. Additional endpoints implement `IGrpcAgentExecutionEndpoint`; those registered in DI are added to `IGrpcEndpointRegistry`, names are case-insensitive and unique.

Result `status` values: `Completed`, `Failed`, `Cancelled`, `BudgetExceeded`, `AuthorizationDenied`, `ApprovalRequired`. Request errors map to gRPC codes: `invalid_request` to `INVALID_ARGUMENT`, `endpoint_not_found` to `NOT_FOUND`, `streaming_disabled` to `FAILED_PRECONDITION`, anything else to `INTERNAL`; a missing or wrong token is `UNAUTHENTICATED`.

Runs always start with `AgentRunExecutionMode.Model`: text from a caller is never read as a tool plan, and a run fails with `model_execution_unavailable` when no chat client resolves (`DefaultGrpcRuntimeExecutor`).

## Execution flow

```mermaid
sequenceDiagram
    participant C as gRPC client
    participant S as GrpcChannelService
    participant T as ServiceTokenTenantResolver
    participant E as IGrpcAgentExecutionEndpoint
    participant R as IGrpcRuntimeExecutor
    C->>S: Execute / ExecuteStream + authorization: Bearer token
    S->>T: resolve tenant from the token
    T-->>S: tenant id (or UNAUTHENTICATED)
    S->>S: size and JSON checks, endpoint lookup
    S->>E: BuildPlanAsync(tenant, payload)
    E->>R: ExecuteAsync(plan)
    R-->>S: AgentRunEvent stream
    S-->>C: response or stream, audit entry per execution
```

Authentication runs before payload validation, so an unauthenticated caller learns nothing about request validation. When an `ISecurityAuditStore` is registered, one audit entry per execution records the endpoint, tenant, correlation id, session key, run id, outcome and failure reason.

## Registration

```csharp
builder.Services.AddGrpcChannel(builder.Configuration);

var app = builder.Build();
app.MapGrpcChannel();
```

Package `Lari.AI.Channels.Grpc` (ASP.NET Core gRPC). The host must also provide the agent runtime that `IGrpcRuntimeExecutor` calls. `MapGrpcChannel()` maps the service only when `Enabled` is true.

## Configuration

Module `grpc` (`Modules:grpc:*`, fallback `GRPC_*` for the scalar keys).

| Key | Default | Secret | Effect |
| --- | --- | --- | --- |
| `Enabled` | `false` | no | Disabled by default; the service is not mapped when false. |
| `ServerName` | `lari-grpc` | no | Server identity label (module descriptor and options). It is stored but not reported to clients yet. |
| `MaxReceiveMessageSize` | 4194304 (4 MiB) | no | Applied to the gRPC transport and checked against the UTF-8 size of `payload`. Must be positive. |
| `MaxSendMessageSize` | 4194304 (4 MiB) | no | Applied to the gRPC transport. Must be positive. |
| `EnableStreaming` | `true` | no | Allows `ExecuteStream`. |
| `ServiceTokens` | empty | yes | List of `{ TenantId, TokenHash }` or `{ TenantId, Token }`; read from `Modules:grpc:ServiceTokens:{n}:*` only (no `GRPC_*` fallback). |

```json
{
  "Modules": {
    "grpc": {
      "Enabled": true,
      "ServiceTokens": [
        { "TenantId": "tenant-a", "TokenHash": "<lowercase-sha256-hex>" }
      ]
    }
  }
}
```

Each entry must set a non-empty `TenantId` and exactly one of `TokenHash` (hex SHA-256 of the token, 64 characters; preferred so raw tokens stay out of configuration) or `Token` (hashed in memory at startup). Duplicate tokens are refused. Environment form: `Modules__grpc__ServiceTokens__0__TokenHash`.

## Security, limits and failures

- The token travels in the `authorization` metadata entry as `Bearer <token>`. Digests are compared in constant time against every configured token. The token selects the tenant; client metadata can never select or override it.
- The tenant resolver is built at composition time. An enabled channel with no tokens, an entry without a tenant, a malformed hash, an entry with both or neither of `Token` and `TokenHash`, or a duplicated token stops the host from starting.
- Serve the channel over TLS: bearer credentials are in gRPC metadata. The package does not terminate TLS.
- There is no per-call quota or rate limit; the size limits are the only bound the package applies. Deadlines are the caller's.
- Endpoint names, tenants and token hashes are operator-owned; `payload` and `metadata` are caller data.

## Limitations

`Lari.AI.Channels.Grpc.Tests` cover the application service, endpoints, DI and an in-process integration path (ASP.NET `TestServer`). No test targets a deployed proxy, real TLS or a load profile.

## Related documentation

[Channel packages](index.md), [Distribution](../distribution/index.md) for the separate worker transport, [package inventory](../packages/index.md), [security](../security/index.md).
