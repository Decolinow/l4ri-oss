using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// The built-in executor with no model: it emits the run lifecycle events and streams the request input back in chunks.
/// </summary>
public sealed class DefaultAgentExecutor : IAgentExecutor
{
    /// <inheritdoc />
    public async IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        AgentExecutionContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var runId = context.RunId;
        var sequence = 0L;
        var tenantId = context.Request.TenantId;

        yield return CreateEvent(runId, ++sequence, AgentRunEventType.RunStarted, $"Run started for agent '{context.Agent.Name}'.", tenantId);
        yield return CreateEvent(runId, ++sequence, AgentRunEventType.AgentStarted, $"Agent '{context.Agent.Name}' is preparing execution.", tenantId);
        yield return CreateEvent(runId, ++sequence, AgentRunEventType.ModelRequestStarted, "Executing the deterministic request pipeline.", tenantId);

        foreach (var chunk in ChunkResponse(context.Request.Input))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return CreateEvent(runId, ++sequence, AgentRunEventType.OutputDeltaProduced, chunk, tenantId);
        }

        if (context.Limits.MaxExecutionDuration > TimeSpan.Zero)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        yield return CreateEvent(runId, ++sequence, AgentRunEventType.RunCompleted, $"Run completed for '{context.Agent.Name}'.", tenantId);
    }

    private static AgentRunEvent CreateEvent(AgentRunId runId, long sequence, AgentRunEventType type, string message, string tenantId)
        => new(type, message, DateTimeOffset.UtcNow)
        {
            RunId = runId,
            TenantId = tenantId,
            Sequence = sequence
        };

    private static IEnumerable<string> ChunkResponse(string input)
    {
        var response = $"Echo: {input}";
        for (var i = 0; i < response.Length; i += 8)
        {
            yield return response[i..Math.Min(i + 8, response.Length)];
        }
    }
}
