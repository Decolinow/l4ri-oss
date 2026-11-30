using System.Text;

namespace Lari.AI.Observability.Logging.Naming;

/// <summary>
/// The naming contract of log fields at the export sinks. Code keeps idiomatic PascalCase message properties
/// (<c>RunId</c>, <c>TenantHash</c>); the Loki sink and the OTLP log sink write them as snake case (<c>run_id</c>,
/// <c>tenant_hash</c>) so one field has one name in every backend and in every query.
/// </summary>
/// <remarks>
/// A name that already contains a <c>.</c> or an <c>_</c> or has no upper-case letter (<c>tenant_id</c>, <c>trace_id</c>,
/// <c>service.version</c>) is returned unchanged. An acronym is one word: <c>HTTPStatus</c> becomes <c>http_status</c>.
/// </remarks>
public static class LogPropertyNamePolicy
{
    /// <summary>Converts one property name to snake case; names that are already snake case, dotted or lower case are unchanged.</summary>
    public static string Apply(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;

        var needsWork = false;
        foreach (var c in name)
        {
            if (c is '.' or '_') return name;
            if (char.IsUpper(c)) needsWork = true;
        }

        if (!needsWork) return name;

        var builder = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                var hasPrevious = i > 0;
                var previousLowerOrDigit = hasPrevious && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1]));
                var acronymEnd = hasPrevious && char.IsUpper(name[i - 1]) && i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (previousLowerOrDigit || acronymEnd) builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Maps the property names of one event. Two names that end up equal keep the one that was already snake case and drop the
    /// converted duplicate (<c>TenantId</c> next to <c>tenant_id</c>); between two converted names the first one wins. A dropped name
    /// maps to <c>null</c> unless it is in <paramref name="keepWhenReferenced"/> (the properties a message template renders), which
    /// keep their own name instead. With <see cref="LogPropertyNames.Preserve"/> every name maps to itself.
    /// </summary>
    public static Dictionary<string, string?> Map(IEnumerable<string> names, LogPropertyNames mode, ISet<string>? keepWhenReferenced = null)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        var list = names as IList<string> ?? names.ToList();
        if (mode == LogPropertyNames.Preserve)
        {
            foreach (var name in list) map[name] = name;
            return map;
        }

        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in list)
        {
            if (Apply(name) == name)
            {
                map[name] = name;
                taken.Add(name);
            }
        }

        foreach (var name in list)
        {
            if (map.ContainsKey(name)) continue;
            var converted = Apply(name);
            map[name] = taken.Add(converted) ? converted : keepWhenReferenced?.Contains(name) == true ? name : null;
        }

        return map;
    }
}

/// <summary>How the export sinks name the properties of a log event (<c>PropertyNames</c> of each sink).</summary>
public enum LogPropertyNames
{
    /// <summary>Snake case (default): <c>RunId</c> is written as <c>run_id</c>.</summary>
    SnakeCase = 0,

    /// <summary>The names as the code wrote them: the documented way to keep a field naming for a downstream consumer.</summary>
    Preserve = 1,
}

/// <summary>Parses the configured log property naming.</summary>
public static class LogPropertyNamesParser
{
    /// <summary>Reads <c>SnakeCase</c> or <c>Preserve</c> (any case); blank gives the default; anything else is a startup error naming the key.</summary>
    public static LogPropertyNames Parse(string? raw, string key)
    {
        if (string.IsNullOrWhiteSpace(raw)) return LogPropertyNames.SnakeCase;
        var text = raw.Trim().Replace("_", string.Empty, StringComparison.Ordinal);
        if (string.Equals(text, nameof(LogPropertyNames.SnakeCase), StringComparison.OrdinalIgnoreCase)) return LogPropertyNames.SnakeCase;
        if (string.Equals(text, nameof(LogPropertyNames.Preserve), StringComparison.OrdinalIgnoreCase)) return LogPropertyNames.Preserve;
        throw new InvalidOperationException($"{key} must be 'SnakeCase' or 'Preserve'.");
    }
}
