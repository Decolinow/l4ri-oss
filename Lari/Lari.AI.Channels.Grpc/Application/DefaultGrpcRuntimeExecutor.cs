using Lari.AI.Channels.Grpc.Contracts;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Application;

/// <summary>
/// Default executor that projects a normalized execution plan into an
/// <see cref="AgentRunRequest"/> and streams the resulting runtime events.
/// </summary>
public sealed class DefaultGrpcRuntimeExecutor(IAgentRuntime runtime) : IGrpcRuntimeExecutor
{
    private readonly IAgentRuntime _runtime = runtime;

    /// <summary>Runs the plan on the agent runtime and relays its events.</summary>
    /// <remarks>
    /// Builds an <see cref="AgentRunRequest"/> with a fresh version-7 run id, the plan's tenant, and a session id of <c>SessionKey</c> (falling back to <c>ConversationKey</c>).
    /// The execution mode is forced to <see cref="AgentRunExecutionMode.Model"/>, so remote text is never interpreted as a tool plan. Throws <see cref="ArgumentNullException"/> when <paramref name="plan"/> is null.
    /// </remarks>
    /// <param name="plan">The normalized execution plan.</param>
    /// <param name="cancellationToken">Token that cancels the run.</param>
    /// <returns>The runtime event stream of the run.</returns>
    public IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        GrpcEndpointExecutionPlan plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var request = new AgentRunRequest(plan.AgentId, plan.Input)
        {
            RunId = Guid.CreateVersion7(),
            SessionId = plan.SessionKey ?? plan.ConversationKey,
            TenantId = plan.TenantId,
            Channel = AgentChannels.Api,
            // Text from a remote caller is never a tool plan.
            ExecutionMode = AgentRunExecutionMode.Model
        };

        return _runtime.RunAsync(request, cancellationToken);
    }
}
