namespace Lari.AI.Runtime.Memory.Application;

/// <summary>How automatic memory recall reaches the model. Register an instance in the services to change it.</summary>
public sealed record MemoryRecallOptions
{
    /// <summary>
    /// Gives the recalled memories to the model as the result of a <c>recall_memory</c> tool call instead of user text. Memory
    /// is text that can have been written from untrusted content, and a model treats a tool result as data. False by default.
    /// </summary>
    public bool DeliverAsToolResult { get; init; }
}
