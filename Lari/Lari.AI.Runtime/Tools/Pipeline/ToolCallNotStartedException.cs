namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>
/// Thrown by <see cref="IToolCallPipeline.InvokeAsync"/> when an infrastructure dependency failed before the tool body began (the step
/// store refused to begin the call). The tool did not run, so a caller that owns the call may try it again without risking a repeated
/// side effect; any other exception from the pipeline means the tool may have started.
/// </summary>
public sealed class ToolCallNotStartedException(string message, Exception innerException) : Exception(message, innerException);
