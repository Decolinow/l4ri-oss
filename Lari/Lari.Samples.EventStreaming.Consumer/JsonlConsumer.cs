using System.Text.Json;

namespace Lari.Samples.EventStreaming.Consumer;

/// <summary>One Kafka-shaped record as the sample's producer wrote it: topic, key (the run id), headers and the JSON value.</summary>
/// <param name="Topic">The topic the sink chose (default topic or the mapped one).</param>
/// <param name="Key">The record key: the run id.</param>
/// <param name="EventIdHeader">The <c>lari-event-id</c> header, the de-duplication key.</param>
/// <param name="SchemaVersionHeader">The <c>lari-schema-version</c> header.</param>
/// <param name="Value">The JSON value (the serialized event).</param>
public sealed record KafkaShapedRecord(string Topic, string Key, string EventIdHeader, string SchemaVersionHeader, string Value)
{
    /// <summary>The run id: the record key is the bare run id (the guid text), lower case.</summary>
    public string RunKey => Key.ToLowerInvariant();
}

/// <summary>What a consumer reconstructed for one run.</summary>
/// <param name="RunId">The run key.</param>
/// <param name="Events">The run's events once de-duplicated and ordered by sequence.</param>
/// <param name="DuplicatesDropped">How many records repeated an event id already seen.</param>
/// <param name="Gaps">Sequence numbers that no record carried between the first and the last (a route that filters event types leaves gaps by design).</param>
/// <param name="Topics">The distinct topics the run's events arrived on.</param>
public sealed record ConsumedRun(
    string RunId,
    IReadOnlyList<RunEventView> Events,
    int DuplicatesDropped,
    IReadOnlyList<long> Gaps,
    IReadOnlyList<string> Topics);

/// <summary>
/// Reads the sample's Kafka-shaped file the way a consumer of the real topics should: it de-duplicates by the
/// <c>lari-event-id</c> header (delivery is at least once, so a forwarder restart can repeat an event) and puts each run
/// in order by <c>Sequence</c> (a topic map can split one run across topics, and no order is promised across topics).
/// </summary>
public static class JsonlConsumer
{
    /// <summary>Reads every non-blank line of <paramref name="path"/>.</summary>
    public static IReadOnlyList<KafkaShapedRecord> ReadRecords(string path)
    {
        var records = new List<KafkaShapedRecord>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var headers = root.GetProperty("headers");
            records.Add(new KafkaShapedRecord(
                root.GetProperty("topic").GetString() ?? string.Empty,
                root.GetProperty("key").GetString() ?? string.Empty,
                headers.GetProperty("lari-event-id").GetString() ?? string.Empty,
                headers.GetProperty("lari-schema-version").GetString() ?? string.Empty,
                root.GetProperty("value").GetString() ?? string.Empty));
        }

        return records;
    }

    /// <summary>
    /// De-duplicates by event id, groups by run key and orders each run by sequence. Runs are returned in the order of
    /// their first record.
    /// </summary>
    /// <param name="records">The records in arrival order (they may be repeated or shuffled).</param>
    /// <param name="typeNames">Event type names indexed by the numeric type in the value, for display.</param>
    public static IReadOnlyList<ConsumedRun> Consume(IEnumerable<KafkaShapedRecord> records, IReadOnlyList<string>? typeNames = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var runs = new Dictionary<string, (List<RunEventView> Events, HashSet<string> Topics, int Duplicates)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var record in records)
        {
            var runKey = record.RunKey;
            if (!runs.TryGetValue(runKey, out var run))
            {
                run = (new List<RunEventView>(), new HashSet<string>(StringComparer.Ordinal), 0);
                runs[runKey] = run;
                order.Add(runKey);
            }

            if (!seen.Add(record.EventIdHeader))
            {
                runs[runKey] = (run.Events, run.Topics, run.Duplicates + 1);
                continue;
            }

            using var document = JsonDocument.Parse(record.Value);
            run.Events.Add(RunEventView.FromJson(document.RootElement, typeNames));
            run.Topics.Add(record.Topic);
        }

        return order.Select(key =>
        {
            var (events, topics, duplicates) = runs[key];
            var ordered = events.OrderBy(e => e.Sequence).ToList();
            var gaps = new List<long>();
            for (var i = 1; i < ordered.Count; i++)
            {
                for (var missing = ordered[i - 1].Sequence + 1; missing < ordered[i].Sequence; missing++)
                {
                    gaps.Add(missing);
                }
            }

            return new ConsumedRun(key, ordered, duplicates, gaps, topics.Order(StringComparer.Ordinal).ToList());
        }).ToList();
    }
}
