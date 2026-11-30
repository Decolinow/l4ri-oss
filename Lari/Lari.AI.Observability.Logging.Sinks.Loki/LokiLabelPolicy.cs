using System.Text;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>
/// Chooses the Loki index labels of an event. Only names on the configured
/// allow-list can become labels; values come from a fixed source per name
/// (level, host application, environment) or from the event property of the
/// same name, and never from any property outside the allow-list.
/// </summary>
internal sealed class LokiLabelPolicy
{
    internal const int MaxLabelValueLength = 128;

    private readonly string[] _names;
    private readonly string? _serviceName;
    private readonly string? _environment;

    internal LokiLabelPolicy(IEnumerable<string> allowList, string? serviceName, string? environment)
    {
        _names = SanitizeNames(allowList).ToArray();
        _serviceName = serviceName;
        _environment = environment;
    }

    internal IReadOnlyList<string> Names => _names;

    /// <summary>Applies the Loki label name rules: <c>[a-zA-Z_][a-zA-Z0-9_]*</c>, no duplicates.</summary>
    internal static List<string> SanitizeNames(IEnumerable<string> names)
    {
        var result = new List<string>();
        foreach (var name in names)
        {
            var sanitized = SanitizeName(name);
            if (sanitized.Length > 0 && !result.Contains(sanitized, StringComparer.Ordinal))
                result.Add(sanitized);
        }

        return result;
    }

    internal static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var builder = new StringBuilder(name.Length + 1);
        foreach (var c in name.Trim())
            builder.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');

        if (builder.Length > 0 && char.IsAsciiDigit(builder[0])) builder.Insert(0, '_');
        return builder.ToString();
    }

    internal static string SanitizeValue(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, MaxLabelValueLength));
        foreach (var c in value)
        {
            if (builder.Length >= MaxLabelValueLength) break;
            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString().Trim();
    }

    internal static string LevelName(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "trace",
        LogEventLevel.Debug => "debug",
        LogEventLevel.Information => "info",
        LogEventLevel.Warning => "warn",
        LogEventLevel.Error => "error",
        _ => "fatal",
    };

    /// <summary>Returns the label set of the event, ordered by label name.</summary>
    internal KeyValuePair<string, string>[] Resolve(LogEvent logEvent)
    {
        var labels = new List<KeyValuePair<string, string>>(_names.Length);
        foreach (var name in _names)
        {
            var value = ValueFor(name, logEvent);
            if (!string.IsNullOrWhiteSpace(value))
                labels.Add(new KeyValuePair<string, string>(name, value));
        }

        labels.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
        return labels.ToArray();
    }

    internal static string KeyOf(KeyValuePair<string, string>[] labels)
    {
        var builder = new StringBuilder();
        foreach (var (name, value) in labels)
            builder.Append(name).Append('\u0001').Append(value).Append('\u0002');
        return builder.ToString();
    }

    private string? ValueFor(string name, LogEvent logEvent)
    {
        string? raw = name switch
        {
            "level" => LevelName(logEvent.Level),
            "service_name" => string.IsNullOrWhiteSpace(_serviceName) ? ScalarText(logEvent, "Application") : _serviceName,
            "deployment_environment" => _environment ?? ScalarText(logEvent, "Environment"),
            _ => PropertyForLabel(logEvent, name),
        };

        return raw is null ? null : SanitizeValue(raw);
    }

    private static string? PropertyForLabel(LogEvent logEvent, string label)
    {
        foreach (var (key, value) in logEvent.Properties)
        {
            if (string.Equals(SanitizeName(key), label, StringComparison.OrdinalIgnoreCase))
                return ScalarText(value);
        }

        return null;
    }

    private static string? ScalarText(LogEvent logEvent, string property) =>
        logEvent.Properties.TryGetValue(property, out var value) ? ScalarText(value) : null;

    private static string? ScalarText(LogEventPropertyValue value) =>
        value is ScalarValue { Value: not null } scalar ? Convert.ToString(scalar.Value, System.Globalization.CultureInfo.InvariantCulture) : null;
}
