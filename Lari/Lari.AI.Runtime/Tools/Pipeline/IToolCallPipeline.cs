namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// The single path of a tool call: resolve, validate, authorize, approve, limit (prepare), then invoke,
/// bound and record. Two methods because a caller publishes its "started" event after approval and
/// before the invocation.
/// </summary>
public interface IToolCallPipeline
{
    /// <summary>Resolves, validates, authorizes, approves and limits the call. Nothing runs yet.</summary>
    ValueTask<PreparedToolCall> PrepareAsync(ToolCallRequest request, CancellationToken cancellationToken = default);

    /// <summary>Invokes a prepared call, bounds its output and records it.</summary>
    ValueTask<ToolCallResult> InvokeAsync(PreparedToolCall prepared, CancellationToken cancellationToken = default);
}
