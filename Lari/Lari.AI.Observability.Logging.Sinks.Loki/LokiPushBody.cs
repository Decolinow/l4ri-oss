using System.Buffers;
using System.Globalization;
using System.Text.Json;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>
/// Builds the JSON body of <c>POST /loki/api/v1/push</c>: one stream per label
/// set (ordered by label set), values ordered by timestamp inside a stream,
/// each value <c>[timestamp-ns, line, {structured metadata}]</c>.
/// </summary>
internal static class LokiPushBody
{
    internal static byte[] Build(IReadOnlyList<LokiEntry> entries)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(1024, entries.Count * 160));
        using (var writer = new Utf8JsonWriter(buffer, LokiJson.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("streams");

            foreach (var group in entries
                .GroupBy(static e => e.LabelKey, StringComparer.Ordinal)
                .OrderBy(static g => g.Key, StringComparer.Ordinal))
            {
                var first = group.First();
                writer.WriteStartObject();

                writer.WriteStartObject("stream");
                foreach (var (name, value) in first.Labels) writer.WriteString(name, value);
                writer.WriteEndObject();

                writer.WriteStartArray("values");
                foreach (var entry in group.OrderBy(static e => e.TimestampNanoseconds))
                {
                    writer.WriteStartArray();
                    writer.WriteStringValue(entry.TimestampNanoseconds.ToString(CultureInfo.InvariantCulture));
                    writer.WriteStringValue(entry.Line);
                    if (entry.Metadata.Length > 0)
                    {
                        writer.WriteStartObject();
                        foreach (var (name, value) in entry.Metadata) writer.WriteString(name, value);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }
}
