using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>The result of the invoke, bound and record stages.</summary>
public sealed record ToolCallResult(
    ToolCallStatus Status,
    ToolInvocationResult Result,
    ToolDescriptor? Descriptor = null,
    Exception? Error = null);
