using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Channels.Grpc.Contracts;

/// <summary>
/// Deterministic, transport-agnostic execution plan produced by an endpoint's
/// <c>BuildPlanAsync</c> and executed through the shared runtime executor.
/// </summary>
public sealed record GrpcEndpointExecutionPlan(
    AgentId AgentId,
    string Input,
    string TenantId,
    string ConversationKey,
    string? SessionKey,
    string? CorrelationId);
