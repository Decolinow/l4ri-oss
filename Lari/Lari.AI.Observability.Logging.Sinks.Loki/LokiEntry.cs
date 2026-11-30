namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>One formatted log line ready to be placed in a push body.</summary>
internal sealed class LokiEntry
{
    internal LokiEntry(
        long timestampNanoseconds,
        KeyValuePair<string, string>[] labels,
        string labelKey,
        string line,
        KeyValuePair<string, string>[] metadata,
        int approximateBytes)
    {
        TimestampNanoseconds = timestampNanoseconds;
        Labels = labels;
        LabelKey = labelKey;
        Line = line;
        Metadata = metadata;
        ApproximateBytes = approximateBytes;
    }

    internal long TimestampNanoseconds { get; }

    internal KeyValuePair<string, string>[] Labels { get; }

    internal string LabelKey { get; }

    internal string Line { get; }

    internal KeyValuePair<string, string>[] Metadata { get; }

    internal int ApproximateBytes { get; }

    /// <summary>Set only on a flush marker; the loop completes it after the batch before it was sent.</summary>
    internal TaskCompletionSource? FlushMarker { get; init; }

    internal static LokiEntry Flush(TaskCompletionSource marker) =>
        new(0, [], string.Empty, string.Empty, [], 0) { FlushMarker = marker };
}
