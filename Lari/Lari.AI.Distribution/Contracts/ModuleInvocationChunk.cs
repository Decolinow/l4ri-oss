namespace Lari.AI.Distribution.Contracts;

/// <summary>Server-streaming variant for large result sets (e.g. paged rerank output).</summary>
/// <param name="CorrelationId">The correlation id of the request this chunk belongs to.</param>
/// <param name="Sequence">Position of the chunk in the stream.</param>
/// <param name="IsFinal"><see langword="true"/> for the last chunk of the stream.</param>
/// <param name="Payload">Pre-serialized, capability-typed chunk body.</param>
public sealed record ModuleInvocationChunk(
    string CorrelationId,
    int Sequence,
    bool IsFinal,
    ReadOnlyMemory<byte> Payload);
