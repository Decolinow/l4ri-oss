using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>A pipeline that runs nothing, for hosts that build placeholder services without tool access.</summary>
internal sealed class RefusingToolCallPipeline : IToolCallPipeline
{
    public static RefusingToolCallPipeline Instance { get; } = new();

    public ValueTask<PreparedToolCall> PrepareAsync(ToolCallRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new PreparedToolCall(
            request,
            ToolCallStatus.NotVisible,
            null,
            $"Tool '{request.Invocation.ToolName}' is not available."));

    public ValueTask<ToolCallResult> InvokeAsync(PreparedToolCall prepared, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new ToolCallResult(
            prepared.Status,
            new ToolInvocationResult(prepared.Request.Invocation.ToolUseId, prepared.Message ?? string.Empty, IsError: true)));
}
