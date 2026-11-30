using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Distribution.Memory.Contracts;

/// <summary>Wire payload of the response to the <c>rank</c> operation of the <c>memory</c> capability.</summary>
/// <param name="SchemaVersion">The version of the payload format (currently 1).</param>
/// <param name="Ranked">The fused and ranked results.</param>
public sealed record MemoryRankResponsePayload(
    int SchemaVersion,
    IReadOnlyList<MemorySearchResult> Ranked);
