using Lari.AI.Observability.Logging.Naming;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Lari.AI.Observability.Logging.Sinks.Otlp;

/// <summary>
/// Removes event properties before the wrapped OTLP sink turns them into log attributes and names the remaining ones
/// (snake case by default). It sits after the redaction stage, so the redacted event is the one that is filtered. The exclusion
/// list is evaluated on the original name, before the rename.
/// </summary>
internal sealed class PropertyFilteringSink : ILogEventSink, IDisposable
{
    private const string TraceIdProperty = "TraceId";
    private const string SpanIdProperty = "SpanId";

    private readonly ILogEventSink _inner;
    private readonly HashSet<string> _excluded;
    private readonly bool _dropDuplicateTraceProperties;
    private readonly LogPropertyNames _names;

    internal PropertyFilteringSink(
        ILogEventSink inner,
        IEnumerable<string> excluded,
        bool dropDuplicateTraceProperties,
        LogPropertyNames names = LogPropertyNames.SnakeCase)
    {
        _inner = inner;
        _excluded = new HashSet<string>(excluded, StringComparer.Ordinal);
        _dropDuplicateTraceProperties = dropDuplicateTraceProperties;
        _names = names;
    }

    public void Emit(LogEvent logEvent)
    {
        var kept = new List<KeyValuePair<string, LogEventPropertyValue>>(logEvent.Properties.Count);
        var changed = false;
        foreach (var property in logEvent.Properties)
        {
            if (ShouldDrop(logEvent, property.Key)) changed = true;
            else kept.Add(property);
        }

        // A property the message template renders keeps its name when a converted duplicate would otherwise remove it,
        // so the message body never shows a bare {Token}.
        var referenced = _names == LogPropertyNames.SnakeCase
            ? logEvent.MessageTemplate.Tokens.OfType<PropertyToken>().Select(static t => t.PropertyName).ToHashSet(StringComparer.Ordinal)
            : null;
        var names = LogPropertyNamePolicy.Map(kept.Select(static p => p.Key), _names, referenced);
        var properties = new List<LogEventProperty>(kept.Count);
        foreach (var (key, value) in kept)
        {
            var name = names[key];
            if (name is null)
            {
                changed = true;
                continue;
            }

            if (name != key) changed = true;
            properties.Add(new LogEventProperty(name, value));
        }

        if (!changed)
        {
            _inner.Emit(logEvent);
            return;
        }

        _inner.Emit(new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            logEvent.Exception,
            _names == LogPropertyNames.SnakeCase ? RenameTokens(logEvent.MessageTemplate, names) : logEvent.MessageTemplate,
            properties,
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default));
    }

    /// <summary>
    /// The exporter renders the message body from the template and the properties by name, so a renamed property needs its
    /// token renamed too (<c>Run {RunId}</c> becomes <c>Run {run_id}</c>); the template text attribute follows.
    /// </summary>
    private static MessageTemplate RenameTokens(MessageTemplate template, Dictionary<string, string?> names)
    {
        var changed = false;
        var tokens = new List<MessageTemplateToken>();
        foreach (var token in template.Tokens)
        {
            if (token is PropertyToken property
                && names.TryGetValue(property.PropertyName, out var renamed)
                && renamed is not null
                && renamed != property.PropertyName)
            {
                var raw = property.ToString();
                var at = raw.IndexOf(property.PropertyName, StringComparison.Ordinal);
                var rewritten = at < 0 ? raw : string.Concat(raw.AsSpan(0, at), renamed, raw.AsSpan(at + property.PropertyName.Length));
                tokens.Add(new PropertyToken(
                    renamed,
                    rewritten,
                    property.Format,
                    property.Alignment,
                    property.Destructuring));
                changed = true;
            }
            else
            {
                tokens.Add(token);
            }
        }

        return changed ? new MessageTemplate(string.Concat(tokens.Select(static t => t.ToString())), tokens) : template;
    }

    // The Serilog TraceId and SpanId properties (from the span enricher) only duplicate the native OTLP
    // trace_id and span_id fields, so they go only when the event carries the native value.
    private bool ShouldDrop(LogEvent logEvent, string key) =>
        _excluded.Contains(key)
        || (_dropDuplicateTraceProperties
            && ((key == TraceIdProperty && logEvent.TraceId is not null)
                || (key == SpanIdProperty && logEvent.SpanId is not null)));

    public void Dispose() => (_inner as IDisposable)?.Dispose();
}
