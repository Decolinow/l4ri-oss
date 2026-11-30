using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Lari.AI.Core.Observability.Domain;

/// <summary>
/// Client-side latency and errors of the durable stores, recorded through the drivers (MongoDB command events, Npgsql commands), not by
/// wrapping the stores. The labels are <c>store</c> (<c>mongodb</c>, <c>postgresql</c>, <c>qdrant</c> or <c>neo4j</c>), <c>command</c> and <c>collection_group</c>, each from
/// a fixed vocabulary (see <see cref="StoreMetricLabels"/>); a collection or table name, a tenant or a statement is never a label.
/// </summary>
public static class StoreMetrics
{
    /// <summary>The meter name a host's OpenTelemetry pipeline subscribes to.</summary>
    public const string MeterName = "Lari.AI.Persistence";

    /// <summary>Value of the <c>store</c> label for MongoDB.</summary>
    public const string StoreMongoDb = "mongodb";
    /// <summary>Value of the <c>store</c> label for PostgreSQL.</summary>
    public const string StorePostgreSql = "postgresql";
    /// <summary>Value of the <c>store</c> label for Qdrant.</summary>
    public const string StoreQdrant = "qdrant";
    /// <summary>Value of the <c>store</c> label for Neo4j.</summary>
    public const string StoreNeo4j = "neo4j";

    private static readonly Meter Meter = new(MeterName);

    // Store calls last from under a millisecond (an indexed read) to seconds (an aggregation or a full scan).
    private static readonly double[] DurationBuckets = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];

    /// <summary>
    /// Histogram <c>lari.store.duration</c> (seconds): client-side duration of store commands, labelled by <c>store</c>, <c>command</c> and <c>collection_group</c>.
    /// </summary>
    public static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "lari.store.duration",
        unit: "s",
        description: "Client-side duration of store commands, by store, command and collection group",
        advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = DurationBuckets });

    /// <summary>
    /// Counter <c>lari.store.errors</c>: store commands that failed, with the same labels as <see cref="Duration"/>.
    /// </summary>
    public static readonly Counter<long> Errors = Meter.CreateCounter<long>(
        "lari.store.errors",
        unit: "{error}",
        description: "Store commands that failed, by store, command and collection group");

    /// <param name="store">One of <see cref="StoreMongoDb"/>, <see cref="StorePostgreSql"/>, <see cref="StoreQdrant"/> or <see cref="StoreNeo4j"/>.</param>
    /// <param name="command">A value of <see cref="StoreMetricLabels"/> (already folded to the fixed vocabulary).</param>
    /// <param name="collectionGroup">A value of <see cref="StoreMetricLabels.Groups"/>.</param>
    public static void Record(string store, string command, string collectionGroup, TimeSpan duration, bool failed)
    {
        var tags = new TagList
        {
            { "store", store },
            { "command", command },
            { "collection_group", collectionGroup }
        };
        Duration.Record(duration.TotalSeconds, tags);
        if (failed)
        {
            Errors.Add(1, tags);
        }
    }

    /// <summary>
    /// Runs <paramref name="call"/> and records its duration, and an error when it throws (a cancellation is not an error). For the stores
    /// whose client has no event hook (Qdrant, Neo4j); the labels are the caller's fixed values.
    /// </summary>
    public static async Task<T> MeasureAsync<T>(string store, string command, string collectionGroup, Func<Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var started = Stopwatch.GetTimestamp();
        var failed = false;
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            failed = true;
            throw;
        }
        finally
        {
            Record(store, command, collectionGroup, Stopwatch.GetElapsedTime(started), failed);
        }
    }

    /// <inheritdoc cref="MeasureAsync{T}(string, string, string, Func{Task{T}})"/>
    public static async Task MeasureAsync(string store, string command, string collectionGroup, Func<Task> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        await MeasureAsync<bool>(store, command, collectionGroup, async () =>
        {
            await call().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }
}
