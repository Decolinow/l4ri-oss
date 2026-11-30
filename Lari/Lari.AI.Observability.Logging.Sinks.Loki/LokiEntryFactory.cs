using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Observability.Logging.Naming;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>
/// Turns a Serilog event into a <see cref="LokiEntry"/>: labels from the
/// allow-list, structured metadata for correlation fields and a JSON line with
/// <c>message</c>, <c>template</c>, <c>exception</c> and scalar properties
/// (nested objects flattened to depth 2), truncated to the configured size.
/// </summary>
internal sealed class LokiEntryFactory
{
    private const int MaxFlattenDepth = 2;
    private const int EntryOverheadBytes = 48;

    private static readonly HashSet<string> MetadataSourceProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "TraceId", "SpanId", "SourceContext", "tenant_id", "TenantId", "correlation_id", "CorrelationId", "Application",
    };

    /// <summary>Resource attributes the host adds to every event. They are the labels <c>service_name</c> and <c>deployment_environment</c>, so the body leaves them out unless asked.</summary>
    private static readonly HashSet<string> ResourceFields = new(StringComparer.Ordinal) { "service.version", "deployment.environment" };

    private readonly LokiLabelPolicy _labels;
    private readonly int _maxLineBytes;
    private readonly bool _structuredMetadata;
    private readonly LogPropertyNames _propertyNames;
    private readonly bool _includeResourceFields;

    internal LokiEntryFactory(LokiSinkOptions options)
    {
        _labels = new LokiLabelPolicy(options.Labels, options.ServiceName, options.Environment);
        _maxLineBytes = options.MaxLineBytes;
        _structuredMetadata = options.StructuredMetadata;
        _propertyNames = options.PropertyNames;
        _includeResourceFields = options.IncludeResourceFields;
    }

    internal LokiEntry Create(LogEvent logEvent)
    {
        var labels = _labels.Resolve(logEvent);
        var metadata = _structuredMetadata ? ExtractMetadata(logEvent) : [];
        var line = FormatLine(logEvent);

        var bytes = EntryOverheadBytes + Encoding.UTF8.GetByteCount(line);
        foreach (var (name, value) in metadata) bytes += name.Length + value.Length;

        return new LokiEntry(
            ToNanoseconds(logEvent.Timestamp),
            labels,
            LokiLabelPolicy.KeyOf(labels),
            line,
            metadata,
            bytes);
    }

    internal static long ToNanoseconds(DateTimeOffset timestamp) =>
        (timestamp.UtcTicks - DateTime.UnixEpoch.Ticks) * 100;

    private static KeyValuePair<string, string>[] ExtractMetadata(LogEvent logEvent)
    {
        var metadata = new List<KeyValuePair<string, string>>(5);

        Add(metadata, "trace_id", logEvent.TraceId?.ToString() ?? Scalar(logEvent, "TraceId"));
        Add(metadata, "span_id", logEvent.SpanId?.ToString() ?? Scalar(logEvent, "SpanId"));
        Add(metadata, "tenant_id", Scalar(logEvent, "tenant_id") ?? Scalar(logEvent, "TenantId"));
        Add(metadata, "correlation_id", Scalar(logEvent, "correlation_id") ?? Scalar(logEvent, "CorrelationId"));
        Add(metadata, "source_context", Scalar(logEvent, "SourceContext"));
        return metadata.ToArray();
    }

    private static void Add(List<KeyValuePair<string, string>> metadata, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        metadata.Add(new KeyValuePair<string, string>(name, Truncate(value, 256)));
    }

    private static string? Scalar(LogEvent logEvent, string name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: not null } scalar
            ? Convert.ToString(scalar.Value, CultureInfo.InvariantCulture)
            : null;

    private string FormatLine(LogEvent logEvent)
    {
        // Pass 1 keeps everything; later passes shrink strings, then drop properties,
        // so the result is always within the limit and the output is deterministic.
        foreach (var (stringLimit, includeProperties) in new[] { (int.MaxValue, true), (1024, true), (512, false) })
        {
            var text = Write(logEvent, stringLimit, includeProperties, truncated: stringLimit != int.MaxValue);
            if (Encoding.UTF8.GetByteCount(text) <= _maxLineBytes) return text;
        }

        return Write(logEvent, Math.Max(32, _maxLineBytes / 8), includeProperties: false, truncated: true);
    }

    private string Write(LogEvent logEvent, int stringLimit, bool includeProperties, bool truncated)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, LokiJson.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("message", Truncate(logEvent.RenderMessage(CultureInfo.InvariantCulture), stringLimit));
            writer.WriteString("template", Truncate(logEvent.MessageTemplate.Text, stringLimit));
            if (logEvent.Exception is not null)
                writer.WriteString("exception", Truncate(logEvent.Exception.ToString(), stringLimit));

            if (includeProperties)
            {
                var names = LogPropertyNamePolicy.Map(
                    logEvent.Properties.Keys.Where(key => !MetadataSourceProperties.Contains(key) && (_includeResourceFields || !ResourceFields.Contains(key))),
                    _propertyNames);
                foreach (var (name, value) in logEvent.Properties)
                {
                    if (!names.TryGetValue(name, out var outputName) || outputName is null) continue;
                    WriteValue(writer, outputName, value, 0, stringLimit, _propertyNames);
                }
            }

            if (truncated) writer.WriteBoolean("truncated", true);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter writer, string name, LogEventPropertyValue value, int depth, int stringLimit, LogPropertyNames propertyNames)
    {
        switch (value)
        {
            case ScalarValue scalar:
                WriteScalar(writer, name, scalar.Value, stringLimit);
                break;
            case StructureValue structure when depth < MaxFlattenDepth:
                foreach (var member in structure.Properties)
                    WriteValue(
                        writer,
                        name + "." + (propertyNames == LogPropertyNames.SnakeCase ? LogPropertyNamePolicy.Apply(member.Name) : member.Name),
                        member.Value,
                        depth + 1,
                        stringLimit,
                        propertyNames);
                break;
            case SequenceValue sequence when sequence.Elements.All(static e => e is ScalarValue):
                writer.WriteStartArray(name);
                foreach (var element in sequence.Elements)
                    WriteScalarValue(writer, ((ScalarValue)element).Value, stringLimit);
                writer.WriteEndArray();
                break;
            default:
                writer.WriteString(name, Truncate(value.ToString(), stringLimit));
                break;
        }
    }

    private static void WriteScalar(Utf8JsonWriter writer, string name, object? value, int stringLimit)
    {
        writer.WritePropertyName(name);
        WriteScalarValue(writer, value, stringLimit);
    }

    private static void WriteScalarValue(Utf8JsonWriter writer, object? value, int stringLimit)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(Truncate(text, stringLimit));
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int or long or short or byte or sbyte or ushort or uint:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case ulong unsigned:
                writer.WriteNumberValue(unsigned);
                break;
            case double d when double.IsFinite(d):
                writer.WriteNumberValue(d);
                break;
            case float f when float.IsFinite(f):
                writer.WriteNumberValue(f);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case DateTimeOffset offset:
                writer.WriteStringValue(offset.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime dateTime:
                writer.WriteStringValue(dateTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteStringValue(Truncate(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, stringLimit));
                break;
        }
    }

    internal static string Truncate(string value, int maxChars)
    {
        if (value.Length <= maxChars) return value;

        var length = maxChars;
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }
}
