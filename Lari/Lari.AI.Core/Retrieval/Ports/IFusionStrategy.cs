using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Merges the ranked lists of several retrieval strategies into one.</summary>
public interface IFusionStrategy
{
    /// <summary>Name of the strategy.</summary>
    string Name { get; }

    /// <summary>
    /// Merges the lists (keyed by the name of the strategy that produced them) and returns at most <paramref name="topK"/> results, best first.
    /// </summary>
    IReadOnlyList<RankedResult> Fuse(
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5);
}
