using System.Text.Json.Nodes;

namespace Lari.AI.Channels.Grpc.Contracts;

/// <summary>
/// Everything an endpoint needs to build a normalized execution plan: the
/// server-resolved tenant and the normalized channel execution request.
/// </summary>
public sealed record GrpcEndpointExecutionContext(
    string TenantId,
    string EndpointName,
    string ConversationKey,
    string? SessionKey,
    string? CorrelationId,
    JsonNode? Payload,
    JsonNode? Metadata);
