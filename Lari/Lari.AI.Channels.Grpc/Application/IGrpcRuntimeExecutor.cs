using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Application;

/// <summary>
/// Bridge from the gRPC channel to LARI Runtime. Implementations call
/// <see cref="Lari.AI.Core.Agents.Ports.IAgentRuntime"/> (a Core port) — the
/// transport never calls a provider SDK directly.
/// </summary>
public interface IGrpcRuntimeExecutor
{
    /// <summary>Executes a plan and streams the runtime events it produces.</summary>
    /// <param name="plan">The normalized execution plan.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The runtime events of the run, in order.</returns>
    IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        GrpcEndpointExecutionPlan plan,
        CancellationToken cancellationToken);
}
