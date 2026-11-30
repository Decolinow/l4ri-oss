using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Compiled form of <see cref="SinkRouteOptions.MetadataFilters"/>: every filter must match (AND) and a filter value
/// that lists several comma-separated entries matches when any entry equals the event property (OR). Keys name an
/// <see cref="AgentRunEvent"/> property and are case-insensitive; values are compared ordinal and case-sensitive.
/// </summary>
internal sealed class EventMetadataFilter
{
    private static readonly Dictionary<string, Func<AgentRunEvent, IEnumerable<string>>> Selectors =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["TenantId"] = @event => Single(@event.TenantId),
            ["AgentName"] = @event => Single(@event.AgentName),
            ["SessionId"] = @event => Single(@event.SessionId),
            ["RunId"] = @event => RunIdForms(@event.RunId),
            ["RootRunId"] = @event => RunIdForms(@event.RootRunId),
            ["ParentRunId"] = @event => RunIdForms(@event.ParentRunId),
            ["SourceRunId"] = @event => RunIdForms(@event.SourceRunId)
        };

    public static IReadOnlySet<string> SupportedKeys { get; } =
        new HashSet<string>(Selectors.Keys, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> SupportedKeyNames { get; } =
        ["TenantId", "AgentName", "SessionId", "RunId", "RootRunId", "ParentRunId", "SourceRunId"];

    private readonly (Func<AgentRunEvent, IEnumerable<string>> Select, HashSet<string> Allowed)[]? _filters;

    private EventMetadataFilter((Func<AgentRunEvent, IEnumerable<string>>, HashSet<string>)[]? filters)
        => _filters = filters;

    /// <summary>Builds the filter once per route. An unsupported key makes the route match nothing (fail closed).</summary>
    public static EventMetadataFilter Compile(SinkRouteOptions route)
    {
        if (route.MetadataFilters.Count == 0)
        {
            return new EventMetadataFilter([]);
        }

        var filters = new List<(Func<AgentRunEvent, IEnumerable<string>>, HashSet<string>)>();
        foreach (var (key, value) in route.MetadataFilters)
        {
            if (!Selectors.TryGetValue(key, out var selector))
            {
                return new EventMetadataFilter(null);
            }

            filters.Add((selector, new HashSet<string>(SplitValues(value), StringComparer.Ordinal)));
        }

        return new EventMetadataFilter([.. filters]);
    }

    public bool Matches(AgentRunEvent @event)
    {
        if (_filters is null)
        {
            return false;
        }

        foreach (var (select, allowed) in _filters)
        {
            if (!select(@event).Any(allowed.Contains))
            {
                return false;
            }
        }

        return true;
    }

    public static IEnumerable<string> SplitValues(string? value)
        => (value ?? string.Empty).Split(',').Select(entry => entry.Trim());

    private static IEnumerable<string> Single(string? value)
        => string.IsNullOrEmpty(value) ? [] : [value];

    // The Guid text is what an operator writes; the record text is the form KafkaEventSink uses as the message key.
    private static IEnumerable<string> RunIdForms(AgentRunId? id)
        => id is null ? [] : [id.Value.ToString(), id.ToString()];
}
