using Lari.AI.Core.Status.Domain;

namespace Lari.AI.Core.Status.Ports;

/// <summary>
/// A source of storage figures that lives next to the store it measures (a database, a vector store, a directory). The storage
/// status service calls every registered source in parallel, each with a timeout; a source that throws or does not answer becomes a card
/// with the state <c>unavailable</c> and never fails the call. A source returns tenant-scope metrics always and host-scope metrics only
/// when <see cref="StorageStatisticsContext.IncludeHost"/> is true, and never a secret, a connection string or an absolute path.
/// </summary>
public interface IStorageStatisticsSource
{
    /// <summary><c>mongodb</c>, <c>postgresql</c>, <c>qdrant</c>, <c>neo4j</c>, <c>redis</c>, <c>object-storage</c>, <c>disk</c> or <c>rag</c>.</summary>
    string Key { get; }

    /// <summary>Name shown for the source.</summary>
    string DisplayName { get; }

    /// <summary>
    /// Collects the statistics the context asks for. A source that cannot answer returns <see cref="StorageSourceStatistics.Without"/> instead of throwing.
    /// </summary>
    ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken);
}
