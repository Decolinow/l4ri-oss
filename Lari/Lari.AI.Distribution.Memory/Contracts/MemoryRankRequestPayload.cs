using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Distribution.Memory.Contracts;

/// <summary>
/// Wire payload for the <c>"memory"</c> capability's <c>"rank"</c>
/// operation. Reuses Core domain types directly (no separate DTOs) —
/// System.Text.Json already round-trips them. Carries the raw per-backend
/// search results and the tenant's <see cref="MemoryRankingPolicy"/> so the
/// worker can run its own, already-wired <c>IMemoryResultRanker</c> against
/// exactly the input a local <c>CompositeMemoryService</c> would have fed it.
/// </summary>
public sealed record MemoryRankRequestPayload(
    int SchemaVersion,
    string ConversationKey,
    IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> ResultsByBackend,
    MemoryRankingPolicy Policy);
