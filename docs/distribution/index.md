← [Documentation home](../README.md)

# Distributed execution

Distribution lets an application run selected capabilities in separate worker processes. The control plane owns tenant policy, capability placement and target selection. A worker serves one capability and receives only the inputs needed for that invocation; it does not need the control plane's system-of-record credentials.

The initial distributed handlers cover Retrieval/RAG and Memory ranking. Distribution is optional: applications can run the same capabilities in-process through Runtime when they do not need a separate module plane.

Capability placement is separate from multi-node agent-run orchestration. Remote Retrieval and Memory handlers do not by themselves lease or recover `AgentRun` execution; select `DistributedAgentRunOrchestrator` explicitly for that behavior. See [distributed orchestration and recovery](../runtime/execution-loop.md#distributed-orchestration-and-recovery).

## Packages and roles

| Package | Role |
| --- | --- |
| `Lari.AI.Distribution` | Invocation/query contracts, target and tenant-binding ports, claim signing and in-memory catalog implementations. |
| `Lari.AI.Distribution.Grpc` | gRPC control-plane and worker services, clients, protocol mapping, authentication, diagnostics and DI extensions. |
| `Lari.AI.Distribution.Retrieval` | Remote RAG invocation and control-plane query handlers. |
| `Lari.AI.Distribution.Memory` | Remote memory-ranking invocation and control-plane query handlers. |

`Lari.AI.Distribution` references Core. The gRPC transport depends on the Distribution contracts and Core, not on Runtime. The host registers its capability handlers and chooses durable implementations for the catalog and tenant-binding ports.

## Capabilities, operations and placement

| Capability id | Worker handler (module plane) | Operations | Control-plane client | Control-plane queries |
| --- | --- | --- | --- | --- |
| `retrieval` | `RetrievalInvocationHandler(IRagServiceFactory, IVectorStore, IRetrievalCollectionResolver, RetrievalUsageCollector)` | `search`, `ingest` | `RemoteRagServiceFactory` / `RemoteRagService` (`IRagServiceFactory`) | `resolve-rag-policy` (parameter `policyId`), `list-enabled-collections` (`RetrievalControlPlaneQueryHandler`) |
| `memory` | `MemoryRankInvocationHandler(IMemoryResultRanker)` | `rank` | `RemoteMemoryResultRanker` | `resolve-memory-policy` (optional parameter `agentId`; `MemoryControlPlaneQueryHandler`) |

Both handlers reject streaming invocation (`NotSupportedException`) and answer an unknown operation or query with `invalid_request`. A handler failure is returned as `retrieval-handler-error` or `memory-handler-error`. Payloads carry a schema version (currently 1).

Which implementation a host uses for a capability is a wiring decision. `DistributedModuleRegistration.AddDistributedCapability<TPort, TLocal, TRemote>(capabilityName, configuration)` in `Lari.AI.Runtime` registers the remote client when `Modules:{capability}:Placement` is `Remote` (case-insensitive) and the in-process implementation for any other or missing value. `Lari.AI.Distribution.Grpc` does not read that key itself; callers name only capabilities that are actually placed remotely when they call `AddDistributionControlPlane`.

## Control-plane setup

Register at least one valid target per remote capability and mark exactly one as the default. The configuration key pattern is `Modules:distribution-target-{capability}-{name}`. Values are `Endpoint` (an absolute gRPC-compatible HTTP(S) URI), `AuthMode` (default `ServiceToken`), `ServiceToken`, `IsDefault` (default false) and `CallTimeoutSeconds` (default 30). In a host, register the control plane and map its gRPC services:

```csharp
builder.Services.AddDistributionControlPlane(
    builder.Configuration,
    "retrieval",
    "memory");

var app = builder.Build();
app.MapDistributionControlPlane();
```

`AddDistributionControlPlane` reads target descriptors for the requested capabilities and fails fast: it throws `InvalidOperationException` when a requested capability has no target section, when a target has a missing, unparseable or non-http(s) `Endpoint`, an empty `ServiceToken` or one shorter than `Modules:distribution-grpc:MinServiceTokenLength` (default 32 characters), or a `CallTimeoutSeconds` that is present but not a positive number, and when a capability has no default or more than one. The message names the section key (for example `Modules:distribution-target-retrieval-cluster-a:ServiceToken`) and never the token value. Sections of capabilities that are not passed to the method are ignored, even if malformed. The reference implementation uses in-memory target and tenant-binding stores; no persistent adapters for these ports ship in this repository, so a host that needs restart or multi-instance safety must provide them.

The host must also register Runtime, the selected storage/search adapters, and the `IControlPlaneQueryHandler` implementations needed by its workers, for example `IControlPlaneQueryHandlerRegistry.Register(new RetrievalControlPlaneQueryHandler(policyStore, catalogStore))` and `Register(new MemoryControlPlaneQueryHandler(memoryPolicyStore))` after the host is built. Each configured target also appears in module administration as a read-only module descriptor named `distribution-target-{capability}-{name}`. The provided sample control plane shows one complete composition.

## Worker setup

Each worker registers the transport, then adds one or more invocation handlers for the capability it serves:

```csharp
builder.Services.AddDistributionModuleWorker(builder.Configuration);

var app = builder.Build();
var worker = app.Services.GetRequiredService<ModuleWorkerOptions>();
var usage = new RetrievalUsageCollector();
app.Services.GetRequiredService<IModuleInvocationHandlerRegistry>()
    .Register(new RetrievalInvocationHandler(
        new DefaultRagServiceFactory(embeddingGenerator, embeddingGeneratorProvider, usage),
        vectorStore,
        new ControlPlaneRetrievalCollectionResolver(
            app.Services.GetRequiredService<IControlPlaneQueryClient>(),
            app.Services.GetRequiredService<ITenantClaimSigner>(),
            worker.TargetName,
            worker.ServiceToken),
        usage));
app.MapDistributionModuleWorker();
```

Configure the `Modules:distribution-control-plane` descriptor with the control-plane endpoint, capability, target name and authentication material. Host startup validates these (`ValidateOnStart`): `Endpoint`, `Capability`, `TargetName` and a `ServiceToken` of at least `MinServiceTokenLength` characters are required, and a failure names the missing key, never the token. A Retrieval worker may connect to Qdrant or another vector index that serves queries; it should not receive the control plane's database connection string. A Memory worker receives the policy query it needs and returns a ranked result.

### Retrieval collections and usage

A retrieval worker's vector index is shared by tenants and the tenant claim does not cover the payload, so the worker checks every `search` and `ingest` call: the collection name must be the vector store name of a collection of the request's tenant. `ControlPlaneRetrievalCollectionResolver` asks the control plane with `list-enabled-collections` on each call, so the control plane must register `RetrievalControlPlaneQueryHandler` with its collection catalog and the worker must be able to reach it. Any other name, including another tenant's, is answered with `retrieval-collection-not-found`, and a failed query fails the call. Vector collections that are not in the RAG catalog, such as long-term memory collections, are therefore refused.

`RemoteRagService` sends the collection's embedding module and model with each call; when the caller names none, the worker takes them from the catalog record. For a module to be honoured, give the worker's factory an `IEmbeddingGeneratorProvider`. The worker keeps no usage ledger: it returns the embedding calls in the response, also when the call failed after them, and `RemoteRagService` records them on the control plane's `IEmbeddingUsageTracker` (pass it to `RemoteRagServiceFactory`), where prices and budgets apply. A call whose response never arrives is not recorded. Upgrade the control plane and the workers together.

## Transport and security

The gRPC transport carries unary and streaming `InvokeModule` calls and read-only `QueryControlPlane` requests. Every request uses an HMAC-SHA256 tenant claim signed with the target's `ServiceToken`, including when `AuthMode` is `Mtls`; configure the same token (at least 32 characters) on the control plane and worker, and use a different token per target. The claim signs tenant, capability, operation, target name, expiry and nonce (`TenantClaim.TargetName`, proto field `DistTenantClaim.target_name`), so it is bound to one target even when two targets share a token: the control plane signs an invocation claim with the target's name, and a worker signs its query claims with its own `TargetName` (`ITenantClaimSigner.Sign(tenantId, capability, operation, targetName, serviceToken)`). The worker checks the signed tenant/capability/operation against the request and requires the claim to name its own target and capability; the control plane checks that the claim names the target in the request, that the target is registered and that the tenant is routed to it (bound to it, or without a usable binding when it is the default target). A claim without a target name (from an older peer) is rejected with `Unauthenticated` and there is no compatibility mode: upgrade the control plane and every worker together.

The default claim lifetime is 30 seconds. A claim is accepted once: after the signature and expiry checks, `ITenantClaimSigner.VerifyAsync` registers the nonce in an `IClaimReplayStore` under the scope `{targetName}` (so the same nonce for two targets does not collide) and rejects a second presentation with `Unauthenticated`. Registration is atomic, so of N concurrent presentations exactly one is admitted. The registration is kept until the claim's expiry plus `ClaimClockSkewSeconds` (default 5), so the store stays bounded by the call rate times the claim lifetime. An expired claim is rejected by the expiry check before it reaches the store. A badly signed claim never consumes a nonce.

`Modules:distribution-grpc:ClaimReplayStore` selects the store:

- `memory` (default) keeps nonces in the process (`InMemoryClaimReplayStore`). It rejects a repeat handled by the same process only; a second replica or a restarted process starts empty and accepts a still-valid captured claim again. This is the documented limit of the default and cannot fail.
- `shared` uses an `IClaimReplayStore` that the host registers, for example `AddLariRedisClaimReplayStore("host:6379")` (`RedisClaimReplayStore`, one atomic `SET lari:claim-replay:{scope}:{nonce} 1 PX {ttl} NX`). Replicas sharing the store, and a restarted process, reject a claim that was already accepted within its lifetime. If `shared` is configured and no store other than the in-memory one is registered, startup fails with a message naming `Modules:distribution-grpc:ClaimReplayStore` and the missing registration. Register the store in both the control plane and every worker.

The shared mode fails closed. When the store throws or does not answer within 2 seconds, the claim is refused and the call ends with gRPC `Unavailable`: the handler is not invoked, and the worker writes a security audit entry (`ModuleInvocationFailed`, outcome `ClaimReplayStoreUnavailable`; the control plane records the usual `ControlPlaneQueryFailed` entry). Availability is therefore tied to the store: a host that prefers availability over strict one-time use keeps `memory`. A claim whose registration succeeded but whose response was lost cannot be reused; the retry of an idempotent `InvokeModule` call signs a fresh nonce, so it is not affected. Claim format and wire messages are unchanged.

Supported channel-auth modes are `ServiceToken` and `Mtls`. `ServiceToken` is always needed to sign/verify tenant claims; `Mtls` additionally presents a client certificate. The host must provide the client certificate and configure server-side validation: a client certificate provider is a constructor argument of `GrpcModuleInvocationClient` (control plane) and `GrpcControlPlaneQueryClient` (worker), and an `Mtls` target or worker without one fails the call with a configuration error. `Modules:distribution-grpc:RequireClientCertificate` enables certificate enforcement; `AllowedClientCertificateThumbprints` contains the accepted certificate thumbprints. An empty allow-list fails closed. The interceptor reads the certificate from the TLS connection or, if none is present, from the base64 `x-forwarded-client-cert` header, then checks only its thumbprint. It does not authenticate the proxy that supplied this header. The forwarded header is honored only when the direct peer address is listed in `Modules:distribution-grpc:TrustedProxyAddresses` (comma-separated IP addresses or CIDR ranges, for example `10.0.0.5,10.20.0.0/16`). The default is empty, which ignores the header: a caller that reaches the service directly, or from any other address, cannot supply an identity this way, and only a real TLS peer certificate is accepted. List only proxies or mesh sidecars that validate the client certificate and replace any caller-supplied copy of the header, and keep direct access to the service blocked by network policy. An entry that is not an IP address or CIDR range fails startup of the interceptor. Use HTTPS/TLS for non-local traffic and keep service tokens and certificates in a secret manager.

Other transport settings under `Modules:distribution-grpc` include `Enabled`, maximum send/receive message sizes, bounded retry attempts and retry delay. Retries apply only to unary `InvokeModule` requests explicitly marked `IsIdempotent=true`, and only for gRPC `Unavailable` or `DeadlineExceeded`; the default is false, so writes are not retried unless the caller opts in. Retries keep the original call deadline and sign a fresh nonce for each attempt. Streaming calls are never retried. Diagnostics expose correlation and OpenTelemetry spans through the activity source `Lari.AI.Distribution.Grpc` (`DistributionDiagnostics.ServiceName`; for example a `ModuleInvocation` client span). Pass that name in `additionalActivitySources` to the OpenTelemetry helper to export them; the host decides where telemetry is exported. The package defines no meter. Span names and tags are listed under [Distribution spans](../observability/index.md#distribution-spans).

## Configuration reference

Worker and transport options (`Modules:distribution-control-plane` and `Modules:distribution-grpc`; these descriptors are read-only in module administration):

| Key | Default | Meaning |
| --- | --- | --- |
| `Modules:distribution-control-plane:Endpoint` | none | Control-plane URL the worker calls for policy queries. |
| `...:Capability`, `...:TargetName` | none | Capability the worker serves and its target name. |
| `...:AuthMode` | `ServiceToken` | `ServiceToken` or `Mtls`. |
| `...:ServiceToken` | none | Required HMAC key for tenant claims in both auth modes, at least `MinServiceTokenLength` characters (checked at startup); use a unique secret per target and keep it in a secret store. |
| `...:CallTimeoutSeconds` | 30 | Deadline of one call. |
| `Modules:distribution-grpc:Enabled` | true | Disables the gRPC services when false. |
| `...:LoadBalancing` | `none` | `round-robin` gives every address the endpoint name resolves to its own connection and takes turns between them, for calls in both directions. The name must resolve to each replica (a Kubernetes headless service, `clusterIP: None`); behind a normal service there is one address and nothing changes. Names are resolved again every 30 seconds. |
| `...:MaxReceiveMessageSize`, `...:MaxSendMessageSize` | 4 MiB | Transport message limits. They apply to the server and to the outbound control-plane client (answers it reads, requests it sends), so a larger result needs the same value on both sides. |
| `...:RequireClientCertificate` | false | Enforce mTLS on the server. |
| `...:AllowedClientCertificateThumbprints` | empty | Comma-separated thumbprints; empty fails closed when a certificate is required. |
| `...:TrustedProxyAddresses` | empty | Comma-separated IP addresses or CIDR ranges of proxies allowed to forward `x-forwarded-client-cert`; empty ignores the header. |
| `...:MinServiceTokenLength` | 32 | Shortest `ServiceToken` accepted at startup, for control-plane targets and for the worker; a shorter token is a configuration error. |
| `...:ClaimReplayStore` | `memory` | `memory` (per process) or `shared` (host-registered `IClaimReplayStore`, for example Redis; claims are refused with `Unavailable` while it is down; startup fails when none is registered). |
| `...:ClaimClockSkewSeconds` | 5 | Seconds a claim's nonce is remembered beyond the claim's expiry. |
| `...:MaxRetryAttempts`, `...:RetryBaseDelayMs` | 2, 200 | Retries of transient transport failures (`Unavailable`, `DeadlineExceeded`) with exponential delay; 0 disables retry. The streaming path is never retried. |

Registration entry points are `AddDistributionControlPlane` and `MapDistributionControlPlane` on the control plane, `AddDistributionModuleWorker` and `MapDistributionModuleWorker` on a worker, and `AddDistributionCore` / `AddDistributionGrpcTransport` for the lower-level composition.

## Limitations

The catalog and tenant-binding stores are in memory; a restart or a second control-plane instance does not share them. Claim replay protection is cluster-wide only with `ClaimReplayStore=shared` and a shared store (Redis is the one adapter shipped); with the default `memory` store it covers one process. There is no MongoDB or PostgreSQL replay store, and replay protection applies to distribution claims only. Only Retrieval/RAG and Memory ranking have remote handlers. The sample topology uses cleartext h2c on a private network and is not a deployment template.

## Configuration checklist

Before placing a capability on a worker, configure all of the following:

1. A control-plane target with the worker's reachable endpoint, capability name, target name and exactly one default per capability.
2. A matching per-target service token of at least 32 characters on both sides for claim signing (startup fails otherwise); when using `Mtls`, also configure a client certificate and the server's thumbprint allow-list.
3. A worker-side `distribution-control-plane` descriptor for policy/query calls.
4. The worker's capability handler and the control-plane query handlers it needs.
5. Durable catalog, binding and job state if restart recovery or multiple control-plane instances are required.
6. Network policy that permits only the intended control-plane/worker calls and an encrypted transport outside local development. If mTLS is terminated by a proxy, trust and protect its forwarded-certificate header as described above.

For a local topology with a REST control plane, Retrieval and Memory workers, see [the distributed sample guide](../examples/distributed.md). That sample uses h2c and placeholder tokens only on a local development network.

## Tests and verification

`Lari.AI.Distribution.Tests` covers claim signatures (including the target binding and a retargeted claim), expiry, nonce replay across two signers sharing a store (replicas), a restart on a surviving store, exactly-one-of-N concurrent presentations, retention until expiry plus skew, target-scoped replay keys, a failing and a hanging store (fail closed) and in-memory target registration. `Lari.AI.Distribution.Grpc.Tests` uses ASP.NET `TestServer` for invocation, callbacks, retry, audit and mTLS paths, covers the control-plane and worker startup validation and rejects a claim bound to another target even when the token is shared; it also runs two worker hosts that share a fake replay store (a duplicate claim sent to the second host is rejected, also after a restart), the `Unavailable` plus audit outcome when the store fails, and the startup failure for `shared` without a registered store. These tests do not validate a deployed proxy, and the Redis store is covered by the shared contract suite and the Redis integration tests, which need a reachable Redis (`LARI_TEST_REDIS`). `Lari.AI.Persistence.Integration.Tests` includes a separate-process run-owner crash and abandoned-run recovery scenario against MongoDB and Redis. The checks do not include a real proxy, a multi-replica, TLS or mTLS deployment, or a load test.
