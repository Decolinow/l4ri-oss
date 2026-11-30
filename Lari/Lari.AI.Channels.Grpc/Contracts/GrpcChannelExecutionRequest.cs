using System.Text.Json.Nodes;

namespace Lari.AI.Channels.Grpc.Contracts;

/// <summary>
/// Normalized channel execution request produced from a transport-specific RPC
/// request. Tenant is filled in by the server-side tenant resolver before any
/// endpoint sees it.
/// </summary>
public sealed record GrpcChannelExecutionRequest(
    string TenantId,
    string EndpointName,
    string ConversationKey,
    string? SessionKey,
    string? CorrelationId,
    JsonNode? Payload,
    JsonNode? Metadata);
