using Grpc.Core;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Observability.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.VectorStorage.Qdrant.Storage;

/// <summary>
/// <see cref="IVectorStore"/> over a Qdrant gRPC client. Every call is timed into <c>lari.store.duration</c> and <c>lari.store.errors</c> (<c>store=qdrant</c>, with a command from the fixed list of
/// <see cref="StoreMetricLabels"/>). A record id that is a GUID is used as the point id; any other id is mapped to a GUID derived from its SHA-256 hash, the original id is kept in the payload
/// key <c>__lari_id</c> and is what searches and reads return. A search, point read, collection-info read or delete by filter on a collection that does not exist (gRPC <c>NotFound</c>) answers empty, null or nothing instead of failing. The store holds
/// no state besides the client and is safe to share; disposing it closes the client only when the store created it, never a client the caller passed in.
/// </summary>
public sealed class QdrantVectorStore : IVectorStore, IDurableMemoryComponent, IDisposable
{
    /// <inheritdoc/>
    public string DurableComponentName => "Qdrant vector store";

    /// <summary>
    /// Payload key holding the record id exactly as the caller supplied it. A Qdrant point id is a GUID or an integer, so
    /// any other id is hashed into a GUID for the point; the payload keeps the original so a search returns it unchanged.
    /// </summary>
    private const string RecordIdKey = "__lari_id";

    private readonly QdrantClient _client;
    private readonly bool _ownsClient;

    /// <summary>Creates the store over an existing client; the store never disposes it.</summary>
    /// <param name="client">Qdrant gRPC client of the cluster this store reads and writes.</param>
    public QdrantVectorStore(QdrantClient client)
    {
        _client = client;
    }

    internal QdrantVectorStore(QdrantClient client, bool ownsClient) : this(client) => _ownsClient = ownsClient;

    /// <summary>Closes the client of a store built from configuration. A client passed to the constructor stays open.</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    // Every call is timed at this boundary into lari.store.duration and lari.store.errors (store=qdrant, a command from the fixed list in
    // StoreMetricLabels.QdrantCommands, collection_group=retrieval). A collection name is tenant-derived and never a label.
    private const string Group = "retrieval";

    /// <inheritdoc/>
    /// <remarks>
    /// Idempotent for a matching collection: when it already exists with the same dimensions and distance nothing is changed, including when another instance creates it concurrently. A collection that exists
    /// with other dimensions or another distance raises <see cref="InvalidOperationException"/>. <see cref="VectorDistance.Euclidean"/> maps to the Qdrant Euclid distance; an undefined value falls back to cosine.
    /// </remarks>
    public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "collection", Group, () => CreateCollectionCoreAsync(collectionName, dimensions, distance, cancellationToken));

    /// <inheritdoc/>
    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "collection", Group, () => DeleteCollectionCoreAsync(collectionName, cancellationToken));

    /// <inheritdoc/>
    /// <remarks>
    /// The metadata becomes the point payload: strings, integers, floats (stored as doubles) and booleans keep their type, any other value is stored as its text; the key <c>__lari_id</c> is reserved for the original id.
    /// Upserting an id that exists replaces the point.
    /// </remarks>
    public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "upsert", Group, () => UpsertCoreAsync(collectionName, records, cancellationToken));

    /// <inheritdoc/>
    /// <remarks>
    /// Every entry of <see cref="VectorSearchParams.Filter"/> must match (AND): integers and booleans are matched as such, any other value as an exact keyword on its text. The server score threshold is sent only when
    /// <see cref="VectorSearchParams.MinScore"/> is above zero, and the result is filtered again with an inclusive comparison. An unknown collection gives an empty list.
    /// </remarks>
    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "search", Group, () => SearchCoreAsync(collectionName, searchParams, cancellationToken));

    /// <inheritdoc/>
    /// <remarks>Duplicate ids are asked for once. The vector is the dense vector of the point and is returned only when <paramref name="includeVectors"/> is true.</remarks>
    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "get", Group, () => GetPointsCoreAsync(collectionName, ids, includeVectors, cancellationToken));

    /// <inheritdoc/>
    /// <remarks>Returns <see langword="null"/> when the collection does not exist. The status is the lower-case Qdrant collection status (for example <c>green</c>); a distance Qdrant reports that has no equivalent is shown as cosine.</remarks>
    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "get", Group, () => GetCollectionInfoCoreAsync(collectionName, cancellationToken));

    /// <inheritdoc/>
    public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "delete", Group, () => DeleteCoreAsync(collectionName, id, cancellationToken));

    /// <inheritdoc/>
    /// <remarks>The filter uses the same condition typing as <see cref="SearchAsync"/>. An empty filter raises <see cref="ArgumentException"/> instead of deleting everything.</remarks>
    public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        => StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "delete", Group, () => DeleteByFilterCoreAsync(collectionName, filter, cancellationToken));

    private async Task CreateCollectionCoreAsync(string collectionName, int dimensions, VectorDistance distance, CancellationToken cancellationToken)
    {
        var qDistance = distance switch
        {
            VectorDistance.Cosine => Distance.Cosine,
            VectorDistance.Euclidean => Distance.Euclid,
            VectorDistance.Dot => Distance.Dot,
            _ => Distance.Cosine
        };

        if (await _client.CollectionExistsAsync(collectionName, cancellationToken))
        {
            await EnsureCompatibleAsync(collectionName, dimensions, qDistance, cancellationToken);
            await EnsurePayloadIndexAsync(collectionName, cancellationToken);
            return;
        }

        try
        {
            await _client.CreateCollectionAsync(
                collectionName,
                new VectorParams
                {
                    Size = (ulong)dimensions,
                    Distance = qDistance
                },
                cancellationToken: cancellationToken);
        }
        catch (RpcException)
        {
            // Another API instance may create the same per-user collection
            // between CollectionExistsAsync and CreateCollectionAsync.
            if (await _client.CollectionExistsAsync(collectionName, cancellationToken))
            {
                await EnsureCompatibleAsync(collectionName, dimensions, qDistance, cancellationToken);
                await EnsurePayloadIndexAsync(collectionName, cancellationToken);
                return;
            }

            throw;
        }

        await EnsurePayloadIndexAsync(collectionName, cancellationToken);
    }

    // Every delete and search of one document filters on its id; without a payload index Qdrant reads every point for that.
    private async Task EnsurePayloadIndexAsync(string collectionName, CancellationToken cancellationToken)
    {
        var info = await _client.GetCollectionInfoAsync(collectionName, cancellationToken);
        if (!info.PayloadSchema.ContainsKey(RagMetadataKeys.DocumentId))
        {
            await _client.CreatePayloadIndexAsync(
                collectionName, RagMetadataKeys.DocumentId, PayloadSchemaType.Keyword, cancellationToken: cancellationToken);
        }
    }

    private async Task EnsureCompatibleAsync(
        string collectionName,
        int dimensions,
        Distance distance,
        CancellationToken cancellationToken)
    {
        var info = await _client.GetCollectionInfoAsync(collectionName, cancellationToken);
        var existing = info.Config.Params.VectorsConfig.Params;
        if (existing.Size != (ulong)dimensions || existing.Distance != distance)
        {
            throw new InvalidOperationException(
                $"Vector collection '{collectionName}' already exists with {existing.Size} dimensions and distance {existing.Distance}; " +
                $"it cannot be created again with {dimensions} dimensions and distance {distance}.");
        }
    }

    private async Task DeleteCollectionCoreAsync(
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.DeleteCollectionAsync(collectionName, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is QdrantException or RpcException)
        {
            // Qdrant reports a collection that is not there as a failed delete; a delete of nothing is not an error.
            if (await _client.CollectionExistsAsync(collectionName, cancellationToken))
            {
                throw;
            }
        }
    }

    private async Task UpsertCoreAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken)
    {
        var points = records.Select(r =>
        {
            // A null metadata value is not stored: the point has no such field, which is what a null filter matches.
            var payload = r.Metadata?.Where(entry => entry.Value is not null).ToDictionary(k => k.Key, v => v.Value.ToPayloadValue()) ?? new Dictionary<string, Value>();
            payload[RecordIdKey] = new Value { StringValue = r.Id };
            return new PointStruct
            {
                Id = ToPointId(r.Id),
                Vectors = r.Vector.ToArray(),
                Payload = { payload }
            };
        }).ToList();

        await _client.UpsertAsync(collectionName, points, cancellationToken: cancellationToken);
    }

    private async Task<IReadOnlyList<VectorSearchResult>> SearchCoreAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken)
    {
        var filter = BuildFilter(searchParams.Filter);

        IReadOnlyList<ScoredPoint> results;
        try
        {
            // The server threshold is only sent for a positive minimum: a zero threshold also drops points whose score is
            // exactly zero. The inclusive minimum is applied below so every store agrees at the boundary.
            results = await _client.QueryAsync(
                collectionName,
                searchParams.Vector.ToArray(),
                filter: filter,
                limit: (ulong)searchParams.Limit,
                scoreThreshold: searchParams.MinScore > 0 ? (float)searchParams.MinScore : null,
                cancellationToken: cancellationToken);
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
        {
            // An unknown collection holds no points.
            return [];
        }

        return results
            .Where(r => r.Score >= searchParams.MinScore)
            .Select(r =>
            {
                var metadata = r.Payload
                    .Where(k => k.Key != RecordIdKey)
                    .ToDictionary(k => k.Key, v => v.Value.ToObject());
                var id = r.Payload.TryGetValue(RecordIdKey, out var original) && original.KindCase == Value.KindOneofCase.StringValue
                    ? original.StringValue
                    : FromPointId(r.Id);
                return new VectorSearchResult(id, r.Score, metadata);
            })
            .ToList();
    }

    private async Task<IReadOnlyList<VectorPoint>> GetPointsCoreAsync(
        string collectionName,
        IReadOnlyList<string> ids,
        bool includeVectors,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return [];
        }

        IReadOnlyList<RetrievedPoint> retrieved;
        try
        {
            retrieved = await _client.RetrieveAsync(
                collectionName,
                ids.Distinct(StringComparer.Ordinal).Select(ToPointId).ToList(),
                withPayload: true,
                withVectors: includeVectors,
                cancellationToken: cancellationToken);
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
        {
            // An unknown collection holds no points.
            return [];
        }

        return retrieved
            .Select(point =>
            {
                var metadata = point.Payload
                    .Where(k => k.Key != RecordIdKey)
                    .ToDictionary(k => k.Key, v => v.Value.ToObject());
                var id = point.Payload.TryGetValue(RecordIdKey, out var original) && original.KindCase == Value.KindOneofCase.StringValue
                    ? original.StringValue
                    : FromPointId(point.Id);
                ReadOnlyMemory<float>? vector = null;
                if (includeVectors && point.Vectors?.Vector is { } stored)
                {
                    vector = ReadDense(stored);
                }

                return new VectorPoint(id, metadata, vector);
            })
            .ToList();
    }

    // An older server fills only the deprecated flat list; a current one fills the dense member.
    private static float[] ReadDense(VectorOutput stored)
    {
        if (stored.Dense is { } dense)
        {
            return dense.Data.ToArray();
        }

#pragma warning disable CS0612
        return stored.Data.ToArray();
#pragma warning restore CS0612
    }

    private async Task<VectorCollectionInfo?> GetCollectionInfoCoreAsync(string collectionName, CancellationToken cancellationToken)
    {
        CollectionInfo info;
        try
        {
            info = await _client.GetCollectionInfoAsync(collectionName, cancellationToken);
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
        {
            return null;
        }

        var vectors = info.Config?.Params?.VectorsConfig?.Params;
        var distance = vectors?.Distance switch
        {
            Distance.Euclid => VectorDistance.Euclidean,
            Distance.Dot => VectorDistance.Dot,
            _ => VectorDistance.Cosine
        };
        return new VectorCollectionInfo(
            (long)info.PointsCount,
            (long)info.IndexedVectorsCount,
            (long)info.SegmentsCount,
            (int)(vectors?.Size ?? 0),
            distance,
            info.Status.ToString().ToLowerInvariant());
    }

    private async Task DeleteCoreAsync(string collectionName, string id, CancellationToken cancellationToken)
    {
        await _client.DeleteAsync(collectionName, ToPointId(id), cancellationToken: cancellationToken);
    }

    private async Task DeleteByFilterCoreAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var qdrantFilter = BuildFilter(filter)
            ?? throw new ArgumentException("A delete by filter needs at least one condition.", nameof(filter));
        try
        {
            await _client.DeleteAsync(collectionName, qdrantFilter, cancellationToken: cancellationToken);
        }
        catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
        {
            // An unknown collection has nothing to delete.
        }
    }

    internal static Filter? BuildFilter(IDictionary<string, object>? conditions)
    {
        Filter? filter = null;
        foreach (var condition in conditions ?? new Dictionary<string, object>())
        {
            // The condition is typed like the payload written by ToPayloadValue: a keyword match never matches an
            // integer, floating point or boolean field. A null is written as no payload field at all, so it matches a point
            // where the field is missing or null. Qdrant has no exact match on a floating point number: it is a range
            // whose two ends are the value.
            var match = condition.Value switch
            {
                null => (Filter)Conditions.IsEmpty(condition.Key),
                sbyte or byte or short or ushort or int or uint or long => (Filter)Conditions.Match(condition.Key, Convert.ToInt64(condition.Value, System.Globalization.CultureInfo.InvariantCulture)),
                ulong unsigned when unsigned <= long.MaxValue => (Filter)Conditions.Match(condition.Key, (long)unsigned),
                bool flag => (Filter)Conditions.Match(condition.Key, flag),
                float or double or decimal => (Filter)Conditions.Range(
                    condition.Key,
                    new global::Qdrant.Client.Grpc.Range
                    {
                        Gte = Convert.ToDouble(condition.Value, System.Globalization.CultureInfo.InvariantCulture),
                        Lte = Convert.ToDouble(condition.Value, System.Globalization.CultureInfo.InvariantCulture)
                    }),
                _ => (Filter)Conditions.MatchKeyword(condition.Key, Convert.ToString(condition.Value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty),
            };
            filter = filter is null ? match : filter & match;
        }

        return filter;
    }

    /// <summary>
    /// Maps a record id to a Qdrant point id. GUID-formatted ids map
    /// directly. Non-GUID ids are mapped to a GUID deterministically derived
    /// from a hash of the string, so the same id always produces the same
    /// point id — both within a process and across restarts — and
    /// <see cref="UpsertAsync"/>/<see cref="DeleteAsync"/> always agree.
    /// (The previous implementation used
    /// <c>Math.Abs(id.GetHashCode())</c> for upsert but the raw string as a
    /// UUID for delete: two different encodings of the same logical id,
    /// and <c>string.GetHashCode()</c> is itself randomized per process, so
    /// deletes silently failed to match and re-upserting after a restart
    /// created duplicate, orphaned points.)
    /// </summary>
    internal static PointId ToPointId(string id)
    {
        if (Guid.TryParse(id, out var guid))
        {
            return new PointId { Uuid = guid.ToString() };
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(id));
        return new PointId { Uuid = new Guid(hash[..16]).ToString() };
    }

    /// <summary>
    /// Extracts the record id from a search hit's <see cref="PointId"/>.
    /// <c>PointId.ToString()</c> renders the protobuf oneof wrapper (e.g.
    /// <c>{ "uuid": "..." }</c>), not the id value itself — using it directly
    /// silently corrupted every <see cref="VectorSearchResult.Id"/> returned
    /// by <see cref="SearchAsync"/>.
    /// </summary>
    internal static string FromPointId(PointId id)
        => id.HasUuid ? id.Uuid : id.Num.ToString();
}

internal static class QdrantExtensions
{
    public static Value ToPayloadValue(this object obj)
    {
        return obj switch
        {
            string s => new Value { StringValue = s },
            sbyte or byte or short or ushort or int or uint or long => new Value { IntegerValue = Convert.ToInt64(obj, System.Globalization.CultureInfo.InvariantCulture) },
            ulong u when u <= long.MaxValue => new Value { IntegerValue = (long)u },
            float or double or decimal => new Value { DoubleValue = Convert.ToDouble(obj, System.Globalization.CultureInfo.InvariantCulture) },
            bool b => new Value { BoolValue = b },
            _ => new Value { StringValue = Convert.ToString(obj, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty }
        };
    }

    public static object ToObject(this Value value)
    {
        return value.KindCase switch
        {
            Value.KindOneofCase.StringValue => value.StringValue,
            Value.KindOneofCase.IntegerValue => value.IntegerValue,
            Value.KindOneofCase.DoubleValue => value.DoubleValue,
            Value.KindOneofCase.BoolValue => value.BoolValue,
            _ => value.ToString()
        };
    }
}
