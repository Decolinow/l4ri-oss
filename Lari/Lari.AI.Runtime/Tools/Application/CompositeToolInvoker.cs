using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;

namespace Lari.AI.Runtime.Tools.Application;

/// <summary>Combines the invokers of several tool registries into one.</summary>
public sealed class CompositeToolInvoker : IToolInvoker
{
    private readonly IEnumerable<(IToolRegistry Registry, IToolInvoker Invoker)> _pairs;

    /// <summary>Creates the invoker from pairs of a registry and the invoker that runs its tools.</summary>
    public CompositeToolInvoker(IEnumerable<(IToolRegistry Registry, IToolInvoker Invoker)> pairs)
    {
        _pairs = pairs;
    }

    /// <inheritdoc />
    public async ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        foreach (var (registry, invoker) in _pairs)
        {
            var descriptor = await registry.GetDescriptorAsync(
                context.ToolName,
                context.TenantId,
                cancellationToken);
            if (descriptor != null)
            {
                return await invoker.InvokeAsync(context, cancellationToken);
            }
        }

        return new ToolInvocationResult(
            context.ToolUseId,
            $"Tool '{context.ToolName}' is not enabled for this tenant.",
            IsError: true)
        {
            ToolName = context.ToolName
        };
    }
}
