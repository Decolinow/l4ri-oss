using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>Executes tool calls.</summary>
public interface IToolInvoker
{
    /// <summary>Executes the call and returns its result.</summary>
    ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default);
}
