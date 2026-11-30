using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Expands a user query into multiple hypothetical answer passages
/// using a language model. Used for HyDE (Hypothetical Document Embeddings)
/// query expansion to improve retrieval recall.
/// </summary>
public interface IQueryExpander
{
    /// <summary>Name of the expander.</summary>
    string Name { get; }

    /// <summary>
    /// Expands the original query into multiple hypothetical answer passages.
    /// </summary>
    /// <param name="query">The original user query.</param>
    /// <param name="count">Number of hypothetical answers to generate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>List of hypothetical answer passages.</returns>
    Task<IReadOnlyList<string>> ExpandAsync(
        string query,
        int count = 3,
        CancellationToken cancellationToken = default);
}
