using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Who keeps a collection that a module writes by itself.</summary>
/// <param name="CollectionId">The collection.</param>
/// <param name="Name">The current name of the thing it belongs to, such as a channel.</param>
/// <param name="Path">The console address where it is looked after; null when there is none.</param>
public sealed record RagCollectionKeeper(Guid CollectionId, string Name, string? Path);

/// <summary>
/// Says which collections a module keeps. A kept collection is read only for people: it changes and goes away where its owner is.
/// The name is read on every call, so it follows renames.
/// </summary>
public interface IRagCollectionKeeperSource
{
    /// <summary>The keepers among <paramref name="collections"/>; a collection nobody here keeps is left out.</summary>
    ValueTask<IReadOnlyList<RagCollectionKeeper>> FindAsync(
        string tenantId, IReadOnlyList<RagCollectionRecord> collections, CancellationToken cancellationToken = default);
}
