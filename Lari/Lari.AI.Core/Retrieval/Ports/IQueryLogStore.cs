using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Stores a record of each RAG search for implicit feedback: the query text plus the chunks the
/// search returned, with rank and score, so downstream consumers can do
/// feedback-based reranking, query clustering, or popular-chunk boosting.
/// Implementations are best-effort — recording must never fail the search.
/// </summary>
public interface IQueryLogStore
{
    /// <summary>The module category the store belongs to; <c>null</c> when it has none.</summary>
    ModuleCategory? RequiredCategory { get; }

    /// <summary>Records one search.</summary>
    Task RecordSearchAsync(QueryLogEntry entry, CancellationToken cancellationToken = default);
}
