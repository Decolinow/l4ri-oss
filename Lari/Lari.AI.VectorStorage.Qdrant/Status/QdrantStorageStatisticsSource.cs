using System.Diagnostics;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;

namespace Lari.AI.VectorStorage.Qdrant.Status;

/// <summary>
/// The Qdrant card of the Storage and health view (host scope only: the tenant's own collections are the <c>rag</c> source's). It lists
/// the collections of the host-default Qdrant and reads each one's points, indexed vectors, segments, dimensions, distance and status
/// through <see cref="QdrantVectorStore.GetCollectionInfoAsync"/>. Disk size is not reported: the gRPC collection info carries none and the
/// install only opens the gRPC port. A failing call is not caught here: the status service turns it into an <c>unavailable</c> card.
/// </summary>
public sealed class QdrantStorageStatisticsSource : IStorageStatisticsSource
{
    internal const int MaxCollections = 200;

    internal const string DiskNote = "Disk size is not available over gRPC.";

    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _list;
    private readonly Func<string, CancellationToken, Task<VectorCollectionInfo?>> _info;

    /// <summary>Creates the source over the host-default Qdrant client; collection details are read through a <see cref="QdrantVectorStore"/> built on the same client.</summary>
    /// <param name="client">Client of the host-default Qdrant instance.</param>
    public QdrantStorageStatisticsSource(QdrantClient client)
        : this(
            token => client.ListCollectionsAsync(token),
            new QdrantVectorStore(client).GetCollectionInfoAsync)
    {
    }

    internal QdrantStorageStatisticsSource(
        Func<CancellationToken, Task<IReadOnlyList<string>>> list,
        Func<string, CancellationToken, Task<VectorCollectionInfo?>> info)
    {
        _list = list;
        _info = info;
    }

    /// <inheritdoc/>
    /// <remarks>Always <c>qdrant</c>.</remarks>
    public string Key => "qdrant";

    /// <inheritdoc/>
    /// <remarks>Always <c>Qdrant</c>.</remarks>
    public string DisplayName => "Qdrant";

    /// <inheritdoc/>
    /// <remarks>
    /// Without <see cref="StorageStatisticsContext.IncludeHost"/> it returns an empty statistics object and calls nothing. Otherwise it lists the collections, reads the first 200 in ordinal name order
    /// (the table is marked truncated beyond that, while the collection total counts all of them), and adds up their points. The severity is red when any collection reports the status <c>red</c>.
    /// </remarks>
    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!context.IncludeHost)
        {
            return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, [], null, [], null, 0);
        }

        var names = (await _list(cancellationToken)).OrderBy(name => name, StringComparer.Ordinal).ToList();
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        long points = 0;
        var severity = StatusSeverity.Ok;
        foreach (var name in names.Take(MaxCollections))
        {
            // A collection deleted between the listing and the read is skipped.
            var info = await _info(name, cancellationToken);
            if (info is null)
            {
                continue;
            }

            points += info.Points;
            if (string.Equals(info.Status, "red", StringComparison.OrdinalIgnoreCase))
            {
                severity = StatusSeverity.Red;
            }

            rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["collection"] = name,
                ["points"] = info.Points,
                ["indexedVectors"] = info.IndexedVectors,
                ["segments"] = info.Segments,
                ["dimensions"] = info.Dimensions,
                ["distance"] = info.Distance.ToString(),
                ["status"] = info.Status
            });
        }

        var table = new StorageTable(
            "collections", "Collections",
            [
                new StorageColumn("collection", "Collection", null),
                new StorageColumn("points", "Points", StorageUnit.Count),
                new StorageColumn("indexedVectors", "Indexed vectors", StorageUnit.Count),
                new StorageColumn("segments", "Segments", StorageUnit.Count),
                new StorageColumn("dimensions", "Dimensions", null),
                new StorageColumn("distance", "Distance", null),
                new StorageColumn("status", "Status", null)
            ],
            rows, Truncated: names.Count > MaxCollections, StatusScope.Host);
        IReadOnlyList<StorageMetric> totals =
        [
            new StorageMetric("collections", "Collections", names.Count, StorageUnit.Count, StatusScope.Host),
            new StorageMetric("points", "Points", points, StorageUnit.Count, StatusScope.Host)
        ];
        return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, severity, totals, null, [table], DiskNote, clock.ElapsedMilliseconds);
    }
}
