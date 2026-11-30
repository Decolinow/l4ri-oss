namespace Lari.AI.Distribution.Contracts;

/// <summary>
/// Control plane → module dispatch envelope. Payload is a pre-serialized,
/// capability-typed blob (JSON or binary) — this contract stays stable as
/// new capabilities are added.
/// </summary>
/// <param name="IsIdempotent">
/// <c>true</c> only when executing the operation again has no additional
/// side effects (a read or a pure computation). Transports may retry a
/// transient failure only for idempotent requests: a write whose worker may
/// already have committed the change must not be re-sent. Defaults to
/// <c>false</c> so an operation is never retried unless it opts in.
/// </param>
/// <param name="TenantId">The tenant the call is for; it must match the tenant of <paramref name="Claim"/>.</param>
/// <param name="Capability">The capability that selects the worker-side handler (matched case-insensitively).</param>
/// <param name="Operation">The capability-specific operation to run.</param>
/// <param name="CorrelationId">Caller-chosen id echoed in the response (and in every chunk of a streamed one).</param>
/// <param name="Claim">The signed tenant claim the worker verifies before running the call.</param>
/// <param name="Payload">Pre-serialized, capability-typed request body (JSON or binary).</param>
public sealed record ModuleInvocationRequest(
    string TenantId,
    string Capability,
    string Operation,
    string CorrelationId,
    TenantClaim Claim,
    ReadOnlyMemory<byte> Payload,
    bool IsIdempotent = false);
