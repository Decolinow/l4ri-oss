using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;
using System.Text.Json;

namespace Lari.AI.Persistence.MongoDB.Runs;

/// <summary>
/// One stored AgentRunEvent. The event itself is kept as a JSON blob
/// (EventJson) rather than mapped field-by-field into BSON: AgentRunEvent.Data
/// is an untyped object (often an anonymous type built at the publish site),
/// which BSON's polymorphic object serialization cannot round-trip reliably.
/// This mirrors RedisRunEventBus's existing approach
/// (JsonSerializer.Serialize(@event)) exactly, including the same
/// already-accepted trade-off: Data comes back as a System.Text.Json.JsonElement
/// after deserialization, not its original CLR type -- transparent to every
/// existing consumer, which already handles that shape from the Redis path.
/// RootRunId/SessionId/TenantId/Sequence/Timestamp are pulled out as real
/// fields purely so they can be indexed and queried without deserializing
/// every document.
/// </summary>
/// <param name="Id">Event id (<c>_id</c> of the document); the upsert key that makes replays idempotent.</param>
/// <param name="RootRunId">Root run of the delegation tree (the event's own root, or its run when it has none); indexed with <paramref name="Sequence"/> for history reads.</param>
/// <param name="RunId">The event's own run id; indexed so a nested run's id can also be used to read the history.</param>
/// <param name="SourceRunId">Source run of a projected copy, or <see langword="null"/>; indexed.</param>
/// <param name="SessionId">Chat session of the event, or <see langword="null"/>; indexed with tenant and timestamp, and alone with timestamp and sequence.</param>
/// <param name="TenantId">Tenant that owns the run.</param>
/// <param name="Sequence">Per-run event sequence number.</param>
/// <param name="Timestamp">When the event happened.</param>
/// <param name="EventJson">The full <c>AgentRunEvent</c> serialized with System.Text.Json.</param>
public sealed record MongoAgentRunEventEnvelope(
    Guid Id,
    AgentRunId RootRunId,
    // The event's own RunId and (if it's a projected copy) SourceRunId,
    // indexed separately so GetByRunAsync can also be called with a nested
    // delegated run's own id -- not just the true root -- and still find
    // the same full history. Needed while the "Open delegated run"
    // navigate-to-a-child-run's-own-stream UI still exists; once
    // an inline tree fully replaces it, every caller will already
    // have the root id and these two fields become redundant with
    // RootRunId, but keeping them costs one small index, not a schema
    // migration later.
    AgentRunId RunId,
    AgentRunId? SourceRunId,
    string? SessionId,
    string TenantId,
    long Sequence,
    DateTimeOffset Timestamp,
    string EventJson);

/// <summary>
/// MongoDB-backed <see cref="IAgentRunEventStore"/> over <c>agent_run_events</c>. Events are stored as <see cref="MongoAgentRunEventEnvelope"/>
/// documents, upserted by event id so a replayed feed is idempotent. History reads return only the events published on the root run's own
/// stream (own run id equals root run id), ordered as that stream numbered them.
/// </summary>
public sealed class MongoAgentRunEventStore : IAgentRunEventStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<MongoAgentRunEventEnvelope> _events;

    /// <summary>Binds the store to the <c>agent_run_events</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoAgentRunEventStore(IMongoDatabase database)
    {
        _events = database.GetCollection<MongoAgentRunEventEnvelope>("agent_run_events");
    }

    /// <inheritdoc/>
    /// <remarks>Creates six non-unique indexes: (root run, sequence), run, (run, sequence descending), source run, (tenant, session, timestamp) and (session, timestamp, sequence).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var byRunKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.RootRunId)
            .Ascending(e => e.Sequence);
        var byOwnRunKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.RunId);
        // The seed of a resumed run's counter: the highest sequence of the run's own stream.
        var byOwnRunSequenceKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.RunId)
            .Descending(e => e.Sequence);
        var bySourceRunKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.SourceRunId);
        var bySessionKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.TenantId)
            .Ascending(e => e.SessionId)
            .Ascending(e => e.Timestamp);

        // GetBySessionAsync filters by session only (the port has no tenant argument), so the tenant-prefixed index above cannot serve it:
        // without this one every session read scans the whole events collection, which grows with every run.
        var bySessionOnlyKeys = Builders<MongoAgentRunEventEnvelope>.IndexKeys
            .Ascending(e => e.SessionId)
            .Ascending(e => e.Timestamp)
            .Ascending(e => e.Sequence);

        await _events.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MongoAgentRunEventEnvelope>(byRunKeys),
                new CreateIndexModel<MongoAgentRunEventEnvelope>(byOwnRunKeys),
                new CreateIndexModel<MongoAgentRunEventEnvelope>(byOwnRunSequenceKeys),
                new CreateIndexModel<MongoAgentRunEventEnvelope>(bySourceRunKeys),
                new CreateIndexModel<MongoAgentRunEventEnvelope>(bySessionKeys),
                new CreateIndexModel<MongoAgentRunEventEnvelope>(bySessionOnlyKeys)
            ],
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Upserts by event id; a missing root run id is stored as the event's own run id.</remarks>
    public async ValueTask AppendAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        var envelope = new MongoAgentRunEventEnvelope(
            runEvent.EventId,
            runEvent.RootRunId ?? runEvent.RunId,
            runEvent.RunId,
            runEvent.SourceRunId,
            runEvent.SessionId,
            runEvent.TenantId,
            runEvent.Sequence,
            runEvent.Timestamp,
            JsonSerializer.Serialize(runEvent));

        // The global Redis feed is intentionally replayable. Upsert by the
        // immutable event id makes storage idempotent when an observer
        // restarts or when more than one application instance consumes the
        // same fan-out stream.
        await _events.ReplaceOneAsync(
            e => e.Id == runEvent.EventId,
            envelope,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The highest sequence stored for events whose own run id is <paramref name="runId"/>; 0 when there are none.</remarks>
    public async ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var last = await _events
            .Find(e => e.RunId == runId)
            .SortByDescending(e => e.Sequence)
            .Limit(1)
            .Project(e => e.Sequence)
            .FirstOrDefaultAsync(cancellationToken);
        return last;
    }

    /// <inheritdoc/>
    /// <remarks>The id may be a root run or a nested run: it is first resolved to its root, then the root stream's events after <paramref name="afterSequence"/> are returned in sequence order. Documents that fail to deserialize to an event are skipped.</remarks>
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetByRunAsync(
        AgentRunId rootRunId,
        long afterSequence = 0,
        CancellationToken cancellationToken = default)
    {
        // Resolve whatever id was passed (root, or a nested delegated run's
        // own id -- see the envelope doc comment above) to its true root.
        // Two round trips only on the less-common "not already a root id"
        // path.
        var effectiveRoot = rootRunId;
        var anyMatch = await _events
            .Find(e => e.RootRunId == rootRunId || e.RunId == rootRunId || e.SourceRunId == rootRunId)
            .Limit(1)
            .FirstOrDefaultAsync(cancellationToken);
        if (anyMatch is not null)
        {
            effectiveRoot = anyMatch.RootRunId;
        }

        var documents = await _events
            .Find(e => e.RootRunId == effectiveRoot
                && e.RunId == effectiveRoot
                && e.Sequence > afterSequence)
            .SortBy(e => e.Sequence)
            .ToListAsync(cancellationToken);

        return Deserialize(OnlyRootScoped(documents));
    }

    /// <inheritdoc/>
    /// <remarks>Ordered by timestamp then sequence and capped at <paramref name="limit"/> documents <em>before</em> the non-root copies are filtered out, so fewer than <paramref name="limit"/> events can be returned. The query is not scoped by tenant (the port has no tenant argument).</remarks>
    public async ValueTask<IReadOnlyList<AgentRunEvent>> GetBySessionAsync(
        string sessionId,
        int limit = 5_000,
        CancellationToken cancellationToken = default)
    {
        var documents = await _events
            .Find(e => e.SessionId == sessionId)
            .SortBy(e => e.Timestamp)
            .ThenBy(e => e.Sequence)
            .Limit(limit)
            .ToListAsync(cancellationToken);

        return Deserialize(OnlyRootScoped(documents));
    }

    /// <summary>
    /// Keeps only the entries whose own RunId equals their RootRunId --
    /// i.e. exactly what a client subscribed to the root run's live stream
    /// would have received (InMemoryAgentRuntime.ExecuteDelegationAsync
    /// republishes every nested event onto the root run under RunId ==
    /// root). Every level of a delegation independently publishes its own
    /// native copy too (needed so "Open standalone trace" on a nested run
    /// still works -- see the envelope doc comment), but those extra
    /// entries use *that level's own* Sequence counter, not the root's, so
    /// mixing them into a single Sequence-sorted list would interleave
    /// causally-unrelated numbering. Filtered client-side (not in the Find
    /// predicate above) since the documents are already being pulled into
    /// memory for deserialization regardless.
    /// </summary>
    private static List<MongoAgentRunEventEnvelope> OnlyRootScoped(List<MongoAgentRunEventEnvelope> documents)
        => documents.Where(d => d.RunId == d.RootRunId).ToList();

    private static IReadOnlyList<AgentRunEvent> Deserialize(List<MongoAgentRunEventEnvelope> documents)
        => documents
            .Select(document => JsonSerializer.Deserialize<AgentRunEvent>(document.EventJson))
            .Where(evt => evt is not null)
            .Select(evt => evt!)
            .ToArray();
}
