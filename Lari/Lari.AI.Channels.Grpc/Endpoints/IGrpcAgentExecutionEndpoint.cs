using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Endpoints;

/// <summary>
/// Pluggable execution endpoint contract.
/// Each endpoint shapes its own request into a normalized execution plan and
/// streams runtime events back to the shared channel host.
/// </summary>
public interface IGrpcAgentExecutionEndpoint
{
    /// <summary>Unique endpoint name (matched case-insensitively) that clients pass as <c>endpoint_name</c>.</summary>
    string Name { get; }
    /// <summary>Optional human-readable description; reported as an empty string when <c>null</c>.</summary>
    string? Description { get; }
    /// <summary>Whether the endpoint may be used with <c>ExecuteStream</c>.</summary>
    bool SupportsStreaming { get; }

    /// <summary>Validates the request context and builds the execution plan.</summary>
    /// <param name="context">The server-resolved tenant and the normalized request.</param>
    /// <param name="cancellationToken">Token to cancel planning.</param>
    /// <returns>The plan to execute.</returns>
    /// <exception cref="Lari.AI.Channels.Grpc.Application.GrpcChannelException">The payload is not acceptable for this endpoint.</exception>
    ValueTask<GrpcEndpointExecutionPlan> BuildPlanAsync(
        GrpcEndpointExecutionContext context,
        CancellationToken cancellationToken);

    /// <summary>Executes a plan and streams its runtime events.</summary>
    /// <param name="plan">The plan produced by <see cref="BuildPlanAsync"/>.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The runtime events of the run.</returns>
    IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        GrpcEndpointExecutionPlan plan,
        CancellationToken cancellationToken);
}
