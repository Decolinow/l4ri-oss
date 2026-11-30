using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// Breaks the circular dependency pipeline, invoker, managed tool invoker, placeholder service, placeholder resolver,
/// pipeline: the real <see cref="IToolCallPipeline"/> is resolved on first use, by which time its singleton has finished
/// constructing. It is the pipeline counterpart of <c>DeferredToolInvoker</c>.
/// </summary>
public sealed class DeferredToolCallPipeline(IServiceProvider services) : IToolCallPipeline
{
    private IToolCallPipeline? _resolved;

    private IToolCallPipeline Pipeline => _resolved ??= services.GetRequiredService<IToolCallPipeline>();

    /// <inheritdoc />
    public ValueTask<PreparedToolCall> PrepareAsync(ToolCallRequest request, CancellationToken cancellationToken = default)
        => Pipeline.PrepareAsync(request, cancellationToken);

    /// <inheritdoc />
    public ValueTask<ToolCallResult> InvokeAsync(PreparedToolCall prepared, CancellationToken cancellationToken = default)
        => Pipeline.InvokeAsync(prepared, cancellationToken);
}
