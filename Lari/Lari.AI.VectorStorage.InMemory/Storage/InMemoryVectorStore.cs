using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.VectorStorage.InMemory.Storage;

/// <summary>
/// Brute-force, in-process <see cref="IVectorStore"/> — no external service,
/// so it's exercised by deterministic tests in the default suite rather than
/// <c>Lari.AI.Integration.Tests</c> (unlike <c>QdrantVectorStore</c>, which
/// needs a live Qdrant instance). Search is O(n) per query; fine for the
/// small collections this is meant for, not a production-scale replacement for Qdrant.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private readonly ConcurrentDictionary<string, Collection> _collections = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task CreateCollectionAsync(
        string collectionName,
        int dimensions,
        VectorDistance distance = VectorDistance.Cosine,
        CancellationToken cancellationToken = default)
    {
        var collection = _collections.GetOrAdd(collectionName, static _ => new Collection());
        lock (collection)
        {
            if (collection.Dimensions == 0 && collection.Records.IsEmpty)
            {
                collection.Dimensions = dimensions;
                collection.Distance = distance;
            }
            else if (collection.Dimensions != dimensions || collection.Distance != distance)
            {
                throw new InvalidOperationException(
                    $"Vector collection '{collectionName}' already exists with {collection.Dimensions} dimensions and distance {collection.Distance}; " +
                    $"it cannot be created again with {dimensions} dimensions and distance {distance}.");
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
    {
        _collections.TryRemove(collectionName, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpsertAsync(
        string collectionName,
        IEnumerable<VectorRecord> records,
        CancellationToken cancellationToken = default)
    {
        var collection = _collections.GetOrAdd(collectionName, static _ => new Collection());
        var batch = records.ToArray();
        lock (collection)
        {
            foreach (var record in batch)
            {
                if (collection.Dimensions == 0)
                {
                    collection.Dimensions = record.Vector.Length;
                }

                EnsureDimension(collectionName, collection.Dimensions, record.Vector.Length);
            }

            foreach (var record in batch)
            {
                collection.Records[record.Id] = record;
                collection.Order.TryAdd(record.Id, collection.NextOrder++);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        string collectionName,
        VectorSearchParams searchParams,
        CancellationToken cancellationToken = default)
    {
        if (!_collections.TryGetValue(collectionName, out var collection))
        {
            return Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);
        }

        var query = searchParams.Vector;
        EnsureDimension(collectionName, collection.Dimensions, query.Length);
        var results = collection.Records.Values
            .Where(record => MatchesFilter(record, searchParams.Filter))
            .Select(record => new VectorSearchResult(
                record.Id,
                CosineSimilarity(query.Span, record.Vector.Span),
                record.Metadata ?? new Dictionary<string, object>()))
            .Where(result => result.Score >= searchParams.MinScore)
            .OrderByDescending(result => result.Score)
            .ThenBy(result => collection.Order.GetValueOrDefault(result.Id))
            .Take(searchParams.Limit)
            .ToArray();

        return Task.FromResult<IReadOnlyList<VectorSearchResult>>(results);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(
        string collectionName,
        IReadOnlyList<string> ids,
        bool includeVectors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (!_collections.TryGetValue(collectionName, out var collection))
        {
            return Task.FromResult<IReadOnlyList<VectorPoint>>([]);
        }

        var points = new List<VectorPoint>(ids.Count);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (collection.Records.TryGetValue(id, out var record))
            {
                points.Add(new VectorPoint(
                    record.Id,
                    new Dictionary<string, object>(record.Metadata ?? new Dictionary<string, object>()),
                    includeVectors ? (ReadOnlyMemory<float>?)record.Vector.ToArray() : null));
            }
        }

        return Task.FromResult<IReadOnlyList<VectorPoint>>(points);
    }

    /// <inheritdoc />
    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
    {
        if (!_collections.TryGetValue(collectionName, out var collection))
        {
            return Task.FromResult<VectorCollectionInfo?>(null);
        }

        lock (collection)
        {
            var points = collection.Records.Count;
            return Task.FromResult<VectorCollectionInfo?>(
                new VectorCollectionInfo(points, points, 1, collection.Dimensions, collection.Distance, "green"));
        }
    }

    /// <inheritdoc />
    public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
    {
        if (_collections.TryGetValue(collectionName, out var collection))
        {
            collection.Records.TryRemove(id, out _);
            collection.Order.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.Count == 0)
        {
            throw new ArgumentException("A delete by filter needs at least one condition.", nameof(filter));
        }

        if (_collections.TryGetValue(collectionName, out var collection))
        {
            foreach (var record in collection.Records.Values.Where(record => MatchesFilter(record, filter)).ToArray())
            {
                collection.Records.TryRemove(record.Id, out _);
                collection.Order.TryRemove(record.Id, out _);
            }
        }

        return Task.CompletedTask;
    }

    private static void EnsureDimension(string collectionName, int expected, int actual)
    {
        if (expected != 0 && expected != actual)
        {
            throw new ArgumentException(
                $"Vector collection '{collectionName}' holds {expected}-dimensional vectors; got a vector with {actual} dimensions.");
        }
    }

    private static bool MatchesFilter(VectorRecord record, IDictionary<string, object>? filter)
    {
        if (filter is null || filter.Count == 0)
        {
            return true;
        }

        if (record.Metadata is null)
        {
            return false;
        }

        foreach (var condition in filter)
        {
            if (!record.Metadata.TryGetValue(condition.Key, out var value) || !ValuesMatch(value, condition.Value))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// A string never matches a number or a boolean (and the other way round), as in a payload store with typed fields;
    /// any other pair is compared by its text.
    /// </summary>
    private static bool ValuesMatch(object? stored, object? wanted)
    {
        if (IsTyped(stored) != IsTyped(wanted) && (stored is string || wanted is string))
        {
            return false;
        }

        return Equals(stored?.ToString(), wanted?.ToString());
    }

    private static bool IsTyped(object? value) => value is bool or byte or short or int or long;

    private static double CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var length = Math.Min(a.Length, b.Length);
        if (length == 0)
        {
            return 0.0;
        }

        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        if (normA == 0 || normB == 0)
        {
            return 0.0;
        }

        return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    private sealed class Collection
    {
        public int Dimensions { get; set; }

        public VectorDistance Distance { get; set; } = VectorDistance.Cosine;

        public ConcurrentDictionary<string, VectorRecord> Records { get; } = new(StringComparer.Ordinal);

        /// <summary>The order in which the ids were first added, which orders equal scores.</summary>
        public ConcurrentDictionary<string, long> Order { get; } = new(StringComparer.Ordinal);

        public long NextOrder { get; set; }
    }
}
