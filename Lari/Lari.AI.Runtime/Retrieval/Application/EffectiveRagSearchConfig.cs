using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Outcome of the RAG config resolution chain: the effective
/// <see cref="HybridSearchConfig"/> and the effective query-log toggle for a
/// collection/agent/tenant combination.
/// </summary>
public sealed record EffectiveRagSearchConfig(
    HybridSearchConfig HybridSearch,
    bool QueryLogEnabled,
    string Origin = RagSearchConfigOrigin.ModuleDefault,
    string? PolicyName = null);
