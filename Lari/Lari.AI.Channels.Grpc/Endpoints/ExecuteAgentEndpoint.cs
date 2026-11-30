using System.Text.Json.Nodes;
using Lari.AI.Channels.Grpc.Application;
using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>
/// Default generic endpoint that executes an agent from a JSON payload shaped
/// as <c>{ "agentId": "...", "input": "..." }</c>.
/// </summary>
public sealed class ExecuteAgentEndpoint(IGrpcRuntimeExecutor executor) : IGrpcAgentExecutionEndpoint
{
    private readonly IGrpcRuntimeExecutor _executor = executor;

    /// <summary>Endpoint name: <c>ExecuteAgent</c>.</summary>
    public string Name => "ExecuteAgent";
    /// <summary>Short description reported through the metadata RPCs.</summary>
    public string? Description => "Generic endpoint that executes an agent from a JSON payload (agentId + input).";
    /// <summary>Always <c>true</c>.</summary>
    public bool SupportsStreaming => true;

    /// <inheritdoc/>
    /// <remarks>
    /// The payload must be a JSON object with an <c>agentId</c> string holding a UUID and a non-empty <c>input</c> string; otherwise a <see cref="GrpcChannelException"/> with <c>invalid_request</c> is thrown.
    /// Tenant, conversation key, session key and correlation id are taken from <paramref name="context"/>.
    /// </remarks>
    public ValueTask<GrpcEndpointExecutionPlan> BuildPlanAsync(
        GrpcEndpointExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Payload is not JsonObject payload)
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                "The ExecuteAgent payload must be a JSON object with 'agentId' and 'input' properties.");
        }

        var agentIdNode = payload["agentId"];
        var inputNode = payload["input"];

        if (agentIdNode is not JsonValue agentIdValue
            || !agentIdValue.TryGetValue<string>(out var agentIdText)
            || !Guid.TryParse(agentIdText, out var agentIdGuid))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                "The ExecuteAgent payload requires a valid 'agentId' (UUID).");
        }

        if (inputNode is not JsonValue inputValue
            || !inputValue.TryGetValue<string>(out var input)
            || string.IsNullOrWhiteSpace(input))
        {
            throw new GrpcChannelException(
                GrpcChannelErrorCodes.InvalidRequest,
                "The ExecuteAgent payload requires a non-empty 'input' string.");
        }

        var plan = new GrpcEndpointExecutionPlan(
            new AgentId(agentIdGuid),
            input,
            context.TenantId,
            context.ConversationKey,
            context.SessionKey,
            context.CorrelationId);

        return ValueTask.FromResult(plan);
    }

    /// <inheritdoc/>
    /// <remarks>Delegates to the injected <see cref="IGrpcRuntimeExecutor"/>.</remarks>
    public IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        GrpcEndpointExecutionPlan plan,
        CancellationToken cancellationToken)
        => _executor.ExecuteAsync(plan, cancellationToken);
}
