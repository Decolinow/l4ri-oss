namespace Lari.AI.Observability.Logging.Sinks.Otlp;

/// <summary>
/// Reads the OTLP request headers for logs from the standard variables: <c>OTEL_EXPORTER_OTLP_LOGS_HEADERS</c>, and
/// only when that is not set <c>OTEL_EXPORTER_OTLP_HEADERS</c> (the logs variable wins entirely, entries are not merged).
/// The value is a comma separated <c>key=value</c> list; keys are trimmed and must be HTTP header names, values are URL decoded.
/// Header values are secrets: no message of this class contains one.
/// </summary>
public static class OtlpHeaderParser
{
    /// <summary>Name of the environment variable with the headers of the logs exporter.</summary>
    public const string LogsVariable = "OTEL_EXPORTER_OTLP_LOGS_HEADERS";
    /// <summary>
    /// Name of the environment variable with the headers of every OTLP exporter; used only when the logs variable is not set.
    /// </summary>
    public const string SharedVariable = "OTEL_EXPORTER_OTLP_HEADERS";

    /// <summary>Most entries accepted; more is a configuration error, not silently cut.</summary>
    public const int MaxEntries = 20;

    /// <summary>Longest decoded value accepted, in characters.</summary>
    public const int MaxValueLength = 8192;

    /// <summary>
    /// The headers of the logs variable, else of the shared variable, read through <paramref name="getVariable"/>
    /// (for example <c>name =&gt; configuration[name]</c>, which sees environment variables).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Read(Func<string, string?> getVariable)
    {
        ArgumentNullException.ThrowIfNull(getVariable);
        var logs = getVariable(LogsVariable);
        if (!string.IsNullOrWhiteSpace(logs)) return Parse(logs, LogsVariable);

        var shared = getVariable(SharedVariable);
        return string.IsNullOrWhiteSpace(shared) ? new Dictionary<string, string>() : Parse(shared, SharedVariable);
    }

    /// <summary>Parses a header list; a later entry with the same name (case-insensitive) replaces an earlier one.</summary>
    /// <exception cref="FormatException">An entry has no <c>=</c>, an invalid name, a too long value or one with a control character, or there are more than <see cref="MaxEntries"/> entries. The message names the variable and the entry position, never a value.</exception>
    public static IReadOnlyDictionary<string, string> Parse(string? text, string variable = SharedVariable)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return headers;

        var position = 0;
        foreach (var rawEntry in text.Split(','))
        {
            if (string.IsNullOrWhiteSpace(rawEntry)) continue;
            position++;
            if (position > MaxEntries)
                throw new FormatException($"{variable} has more than {MaxEntries} headers.");

            var equals = rawEntry.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
                throw new FormatException($"{variable} entry {position} is not key=value.");

            var name = rawEntry[..equals].Trim();
            if (!IsHeaderName(name))
                throw new FormatException($"{variable} entry {position} has an invalid header name.");

            // An invalid percent escape stays literal, as in the OpenTelemetry SDK exporters.
            var value = Uri.UnescapeDataString(rawEntry[(equals + 1)..].Trim());

            if (value.Length > MaxValueLength)
                throw new FormatException($"{variable} entry {position} ('{name}') is longer than {MaxValueLength} characters.");
            if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                throw new FormatException($"{variable} entry {position} ('{name}') contains a control character.");

            headers[name] = value;
        }

        return headers;
    }

    // RFC 9110 token: letters, digits and !#$%&'*+-.^_`|~
    private static bool IsHeaderName(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name)
        {
            var ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
                || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal);
            if (!ok) return false;
        }

        return true;
    }
}
