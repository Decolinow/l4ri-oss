namespace Lari.AI.Data.Streaming;

/// <summary>Settings of the event streaming pipeline: which events go to which sinks, and whether this instance routes at all.</summary>
public sealed class StreamingOptions
{
    /// <summary>The routes, from sink to the events it receives. With no route no event is written to any sink. Default empty; <c>AddLariPersistentRunEventHistoryStreaming</c> adds a catch-all route for the <c>durable-history</c> sink.</summary>
    public List<SinkRouteOptions> Routes { get; set; } = new();

    /// <summary>
    /// Whether this instance reads the run-event bus and routes events to the sinks (default <c>true</c>). Set to
    /// <c>false</c> on every replica except the designated forwarder: with a shared event bus each enabled instance
    /// routes every event independently, so a transport sink such as Kafka would receive one copy per instance. The
    /// reference API binds it from <c>Lari:Streaming:ObserverEnabled</c>. A disabled instance also writes no persistent
    /// run history through the observer.
    /// </summary>
    public bool ObserverEnabled { get; set; } = true;
}

/// <summary>One route of <see cref="StreamingOptions.Routes"/>: the sink that receives an event, and the conditions the event must meet.</summary>
public sealed class SinkRouteOptions
{
    /// <summary>Name of the target <see cref="ILariEventSink"/> (its <see cref="ILariEventSink.Name"/>, compared case-sensitively). A route whose sink is not registered is skipped. Default empty.</summary>
    public string SinkName { get; set; } = string.Empty;
    /// <summary>Event type names the route accepts, compared case-sensitively with the name of the event type. Empty (the default) accepts every type.</summary>
    public List<string> IncludedEventTypes { get; set; } = new(); // e.g. "MessageStarted", "ToolCallRequested"

    /// <summary>
    /// Event property to required value; every entry must match (AND). Supported keys (case-insensitive):
    /// <c>TenantId</c>, <c>AgentName</c>, <c>SessionId</c>, <c>RunId</c>, <c>RootRunId</c>, <c>ParentRunId</c>,
    /// <c>SourceRunId</c>. Values are compared ordinal and case-sensitive; a comma-separated value matches any of its
    /// entries. An event whose property is null or empty never matches. Validated at host start.
    /// </summary>
    public Dictionary<string, string> MetadataFilters { get; set; } = new();
}
