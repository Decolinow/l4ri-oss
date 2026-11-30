using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>
/// Invokes the tools registered in an <see cref="InMemoryToolRegistry"/>. Agents are not tools: delegation to another agent
/// goes through the runtime's delegation coordinator, for the model loop and for deterministic plans alike.
/// </summary>
public sealed class DefaultToolInvoker(InMemoryToolRegistry? toolRegistry = null) : IToolInvoker
{
    private readonly InMemoryToolRegistry _toolRegistry = toolRegistry ?? new InMemoryToolRegistry();

    /// <inheritdoc />
    public async ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_toolRegistry.TryGet(context.ToolName, out _))
        {
            var reflectionInvoker = new ReflectionToolInvoker(_toolRegistry);
            return await reflectionInvoker.InvokeAsync(context, cancellationToken);
        }

        return new ToolInvocationResult(
            context.ToolUseId,
            $"Tool '{context.ToolName}' is not registered or is no longer available.",
            IsError: true)
        {
            ToolName = context.ToolName
        };
    }
}
