using System.Text.RegularExpressions;
using Serilog.Events;
using Serilog.Parsing;

namespace Lari.AI.Observability.Logging.Redaction;

/// <summary>
/// Redacts a <see cref="LogEvent"/>: denied property names, secret and PII
/// patterns in message text, string property values and exception text.
/// Instances are immutable and thread-safe.
/// </summary>
public sealed class LogRedactor
{
    private const int MaxDepth = 6;

    // Matched as a suffix of the normalized property name (lower-case, no '_', '-' or '.').
    private static readonly string[] DefaultDeniedSuffixes =
    [
        "authorization", "password", "passwd", "pwd", "secret", "token", "apikey", "cookie", "setcookie",
        "connectionstring", "privatekey", "accesskey",
    ];

    // Names that end with a denied suffix but are not credentials.
    private static readonly HashSet<string> SafeNames = new(StringComparer.Ordinal)
    {
        "cancellationtoken",
    };

    // Properties that carry a channel sender; their value is masked when it is a bare phone number.
    private static readonly HashSet<string> PhoneNames = new(StringComparer.Ordinal)
    {
        "senderid", "recipientid", "externalconversationid", "waid", "phone", "phonenumber",
    };

    private readonly bool _enabled;
    private readonly bool _maskNumbers;
    private readonly IReadOnlyList<RedactionPatterns.Rule> _rules;
    private readonly Regex[] _customPatterns;
    private readonly HashSet<string> _extraDenied;
    private readonly HashSet<string> _allowed;

    /// <summary>
    /// Creates the redactor from the options; they are validated. The defaults apply when <c>null</c>.
    /// </summary>
    public LogRedactor(RedactionOptions? options = null)
    {
        options ??= new RedactionOptions();
        options.Validate();

        _enabled = options.Enabled;
        _maskNumbers = !options.DisabledPatterns.Contains("wa-number", StringComparer.OrdinalIgnoreCase);
        _rules = RedactionPatterns.CreateDefaults(
            new HashSet<string>(options.DisabledPatterns, StringComparer.OrdinalIgnoreCase));
        _customPatterns = options.PiiPatterns
            .Select(p => new Regex(p, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant))
            .ToArray();
        _extraDenied = new HashSet<string>(options.PropertyDenyList.Select(Normalize), StringComparer.Ordinal);
        _allowed = new HashSet<string>(options.AllowedProperties.Select(Normalize), StringComparer.Ordinal);
        Options = options;
    }

    /// <summary>The options in force.</summary>
    public RedactionOptions Options { get; }

    /// <summary>Whether redaction is on.</summary>
    public bool Enabled => _enabled;

    /// <summary>
    /// Whether the property is masked by name: not allowed by the options, and on the deny-list or ending in a default denied suffix. Always <c>false</c> when redaction is off.
    /// </summary>
    public bool IsDeniedProperty(string name)
    {
        if (!_enabled || string.IsNullOrEmpty(name)) return false;

        var normalized = Normalize(name);
        if (_allowed.Contains(normalized) || SafeNames.Contains(normalized)) return false;
        if (_extraDenied.Contains(normalized)) return true;

        foreach (var suffix in DefaultDeniedSuffixes)
        {
            if (normalized.EndsWith(suffix, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>Masks secrets and PII in free text. Returns the same instance when nothing matched.</summary>
    public string Scrub(string? text)
    {
        if (!_enabled || string.IsNullOrEmpty(text) || text.Length < 4) return text ?? string.Empty;

        var current = text;
        foreach (var rule in _rules)
            if (rule.Trigger(current)) current = rule.Regex.Replace(current, rule.Evaluator);
        foreach (var custom in _customPatterns)
            current = custom.Replace(current, RedactionOptions.RedactedMarker);

        return string.Equals(current, text, StringComparison.Ordinal) ? text : current;
    }

    /// <summary>
    /// Returns the event with secrets and PII masked in the message template and the properties; the same instance when redaction is off.
    /// </summary>
    public LogEvent Redact(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (!_enabled) return logEvent;

        var changed = false;

        var template = ScrubTemplate(logEvent.MessageTemplate);
        changed |= !ReferenceEquals(template, logEvent.MessageTemplate);

        var properties = new List<LogEventProperty>(logEvent.Properties.Count);
        foreach (var property in logEvent.Properties)
        {
            var value = RedactProperty(property.Key, property.Value, 0);
            if (!ReferenceEquals(value, property.Value)) changed = true;
            properties.Add(ReferenceEquals(value, property.Value) ? new LogEventProperty(property.Key, property.Value) : new LogEventProperty(property.Key, value));
        }

        var exception = RedactException(logEvent.Exception);
        changed |= !ReferenceEquals(exception, logEvent.Exception);

        if (!changed) return logEvent;

        return new LogEvent(
            logEvent.Timestamp,
            logEvent.Level,
            exception,
            template,
            properties,
            logEvent.TraceId ?? default,
            logEvent.SpanId ?? default);
    }

    private MessageTemplate ScrubTemplate(MessageTemplate template)
    {
        var text = Scrub(template.Text);
        var tokenChanged = false;
        var tokens = new List<MessageTemplateToken>();
        foreach (var token in template.Tokens)
        {
            if (token is TextToken textToken)
            {
                var scrubbed = Scrub(textToken.Text);
                if (!ReferenceEquals(scrubbed, textToken.Text))
                {
                    tokenChanged = true;
                    tokens.Add(new TextToken(scrubbed));
                    continue;
                }
            }

            tokens.Add(token);
        }

        return ReferenceEquals(text, template.Text) && !tokenChanged
            ? template
            : new MessageTemplate(text, tokens);
    }

    private LogEventPropertyValue RedactProperty(string name, LogEventPropertyValue value, int depth)
    {
        if (IsDeniedProperty(name)) return new ScalarValue(RedactionOptions.RedactedMarker);
        if (IsPhoneProperty(name, value)) return new ScalarValue("[redacted:phone]");
        return RedactValue(value, depth);
    }

    private bool IsPhoneProperty(string name, LogEventPropertyValue value)
    {
        if (!_maskNumbers || value is not ScalarValue { Value: string or long } scalar) return false;
        var normalized = Normalize(name);
        if (!PhoneNames.Contains(normalized) || _allowed.Contains(normalized)) return false;

        var digits = scalar.Value.ToString()!.TrimStart('+');
        return digits.Length is >= 8 and <= 15 && digits.All(char.IsAsciiDigit);
    }

    private LogEventPropertyValue RedactValue(LogEventPropertyValue value, int depth)
    {
        if (depth > MaxDepth) return new ScalarValue("[truncated]");

        switch (value)
        {
            case ScalarValue { Value: string text }:
            {
                var scrubbed = Scrub(text);
                return ReferenceEquals(scrubbed, text) ? value : new ScalarValue(scrubbed);
            }
            case ScalarValue { Value: Uri uri }:
            {
                var original = uri.OriginalString;
                var scrubbed = Scrub(original);
                return ReferenceEquals(scrubbed, original) ? value : new ScalarValue(scrubbed);
            }
            case StructureValue structure:
            {
                var changed = false;
                var members = new List<LogEventProperty>(structure.Properties.Count);
                foreach (var member in structure.Properties)
                {
                    var redacted = RedactProperty(member.Name, member.Value, depth + 1);
                    if (!ReferenceEquals(redacted, member.Value)) changed = true;
                    members.Add(new LogEventProperty(member.Name, redacted));
                }

                return changed ? new StructureValue(members, structure.TypeTag) : value;
            }
            case DictionaryValue dictionary:
            {
                var changed = false;
                var elements = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
                foreach (var (key, element) in dictionary.Elements)
                {
                    var redacted = key.Value is string keyName && IsDeniedProperty(keyName)
                        ? new ScalarValue(RedactionOptions.RedactedMarker)
                        : RedactValue(element, depth + 1);
                    var redactedKey = RedactValue(key, depth + 1) as ScalarValue ?? key;
                    if (!ReferenceEquals(redacted, element) || !ReferenceEquals(redactedKey, key)) changed = true;
                    elements.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(redactedKey, redacted));
                }

                return changed ? new DictionaryValue(elements) : value;
            }
            case SequenceValue sequence:
            {
                var changed = false;
                var items = new List<LogEventPropertyValue>(sequence.Elements.Count);
                foreach (var item in sequence.Elements)
                {
                    var redacted = RedactValue(item, depth + 1);
                    if (!ReferenceEquals(redacted, item)) changed = true;
                    items.Add(redacted);
                }

                return changed ? new SequenceValue(items) : value;
            }
            default:
                return value;
        }
    }

    private Exception? RedactException(Exception? exception)
    {
        if (exception is null) return null;
        if (exception is RedactedException) return exception;

        var message = Scrub(exception.Message);
        var full = exception.ToString();
        var scrubbedFull = Scrub(full);
        var inner = RedactException(exception.InnerException);

        if (ReferenceEquals(message, exception.Message)
            && ReferenceEquals(scrubbedFull, full)
            && ReferenceEquals(inner, exception.InnerException))
        {
            return exception;
        }

        var exceptionType = exception.GetType();
        return new RedactedException(exceptionType.FullName ?? exceptionType.Name, message, scrubbedFull, inner);
    }

    private static string Normalize(string name)
    {
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 128)];
        var length = 0;
        foreach (var c in name)
        {
            if (c is '_' or '-' or '.' or ' ' or ':') continue;
            if (length == buffer.Length) break;
            buffer[length++] = char.ToLowerInvariant(c);
        }

        return new string(buffer[..length]);
    }
}
