using System.Text.Json;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Integrations;

/// <summary>
/// MongoDB <see cref="IMemoryEmbeddingStateStore"/> (collection <c>memory_embedding_states</c>): one document per tenant, keyed by the
/// tenant id normalised with <c>Trim().ToLowerInvariant()</c> (the <c>_id</c> makes the first insert atomic). The whole state is kept
/// as JSON, and the run state, the run lease and the time of last change are flat fields that are authoritative for those three
/// values. A claim is one atomic <c>findOneAndUpdate</c> over the due documents, so two replicas never get the same run. Instants
/// are stored with the millisecond precision of a BSON date; the time of last change a reader gets is the one the next replace expects.
/// </summary>
public sealed class MongoMemoryEmbeddingStateStore : IMemoryEmbeddingStateStore, IMongoCollectionMigration
{
    private static readonly string[] ActiveRunStates = [nameof(MemoryReindexState.Pending), nameof(MemoryReindexState.Running)];

    private readonly IMongoCollection<StateDocument> _states;

    /// <summary>Binds the <c>memory_embedding_states</c> collection of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the embedding-state collection.</param>
    public MongoMemoryEmbeddingStateStore(IMongoDatabase database)
    {
        _states = database.GetCollection<StateDocument>("memory_embedding_states");
    }

    /// <summary>Creates the <c>ix_mes_run</c> index on <c>(RunState, LeaseUntil)</c>, which serves <see cref="ClaimRunAsync"/>.</summary>
    /// <param name="cancellationToken">Cancels the index creation call.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<StateDocument>.IndexKeys;
        await _states.Indexes.CreateOneAsync(
            new CreateIndexModel<StateDocument>(
                keys.Ascending(document => document.RunState).Ascending(document => document.LeaseUntil),
                new CreateIndexOptions { Name = "ix_mes_run" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or whitespace.</exception>
    public async ValueTask<MemoryEmbeddingState?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = NormalizeTenant(tenantId);
        return (await _states.Find(document => document.Id == key).FirstOrDefaultAsync(cancellationToken))?.ToState();
    }

    /// <inheritdoc />
    /// <remarks>If two first writers race and the upsert fails with a duplicate key, the replace is retried once and then matches the document the other writer created.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="state"/> is null, empty or whitespace.</exception>
    public async ValueTask UpsertAsync(MemoryEmbeddingState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        var document = StateDocument.From(state);
        try
        {
            await _states.ReplaceOneAsync(
                current => current.Id == document.Id, document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Two first writers raced on the upsert: the document exists now, so the replace matches it.
            await _states.ReplaceOneAsync(current => current.Id == document.Id, document, new ReplaceOptions { IsUpsert = true }, cancellationToken);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// With a <c>null</c> <paramref name="expectedUpdatedAt"/> the state is inserted and a duplicate key yields <c>false</c>; otherwise it
    /// is a replace that matches only the stored time of last change (compared at BSON millisecond precision) and returns whether a document matched.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The tenant id of <paramref name="state"/> is null, empty or whitespace.</exception>
    public async ValueTask<bool> TryReplaceAsync(
        MemoryEmbeddingState state, DateTimeOffset? expectedUpdatedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.TenantId);
        var document = StateDocument.From(state);
        if (expectedUpdatedAt is null)
        {
            try
            {
                await _states.InsertOneAsync(document, cancellationToken: cancellationToken);
                return true;
            }
            catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
            {
                return false;
            }
        }

        var expected = expectedUpdatedAt.Value.UtcDateTime;
        var result = await _states.ReplaceOneAsync(
            current => current.Id == document.Id && current.UpdatedAt == expected, document, cancellationToken: cancellationToken);
        return result.MatchedCount == 1;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One atomic <c>findOneAndUpdate</c> over documents whose run state is <c>Pending</c> or <c>Running</c> and whose lease is empty or
    /// older than <paramref name="now"/>, taking the one changed longest ago. It sets the run state to <c>Running</c>, the lease to
    /// <paramref name="leaseUntil"/> and the time of last change to <paramref name="now"/>.
    /// </remarks>
    public async ValueTask<MemoryEmbeddingState?> ClaimRunAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, CancellationToken cancellationToken = default)
    {
        var nowUtc = now.UtcDateTime;
        var filters = Builders<StateDocument>.Filter;
        var due = filters.In(document => document.RunState, ActiveRunStates)
                  & (filters.Eq(document => document.LeaseUntil, null) | filters.Lt(document => document.LeaseUntil, nowUtc));
        var claimed = await _states.FindOneAndUpdateAsync(
            due,
            Builders<StateDocument>.Update
                .Set(document => document.RunState, nameof(MemoryReindexState.Running))
                .Set(document => document.LeaseUntil, leaseUntil.UtcDateTime)
                .Set(document => document.UpdatedAt, nowUtc),
            new FindOneAndUpdateOptions<StateDocument>
            {
                Sort = Builders<StateDocument>.Sort.Ascending(document => document.UpdatedAt),
                ReturnDocument = ReturnDocument.After
            },
            cancellationToken);
        return claimed?.ToState();
    }

    /// <inheritdoc />
    /// <remarks>Ordered by tenant key.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="states"/> is <c>null</c>.</exception>
    public async ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithRunsAsync(
        IReadOnlyCollection<MemoryReindexState> states, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(states);
        var names = states.Select(state => state.ToString()).ToList();
        var documents = await _states
            .Find(Builders<StateDocument>.Filter.In(document => document.RunState, names))
            .SortBy(document => document.Id)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToState()).ToList();
    }

    /// <inheritdoc />
    /// <remarks>Ordered by tenant key; relies on the flat <c>HasPurges</c> field, so a document written before that field existed is not listed.</remarks>
    public async ValueTask<IReadOnlyList<MemoryEmbeddingState>> ListWithPendingPurgesAsync(CancellationToken cancellationToken = default)
    {
        var documents = await _states
            .Find(Builders<StateDocument>.Filter.Eq(document => document.HasPurges, true))
            .SortBy(document => document.Id)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToState()).ToList();
    }

    private static string NormalizeTenant(string tenantId) => tenantId.Trim().ToLowerInvariant();

    /// <summary>The stored shape: the state as JSON and the fields a claim or a replace compares as flat UTC fields.</summary>
    internal sealed class StateDocument
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        /// <summary>The name of the run state; null when the tenant has no run.</summary>
        public string? RunState { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime? LeaseUntil { get; set; }

        [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
        public DateTime UpdatedAt { get; set; }

        public string Data { get; set; } = string.Empty;

        /// <summary>True when the state lists generations still to drop; a document written before the field existed reads as false.</summary>
        public bool HasPurges { get; set; }

        public static StateDocument From(MemoryEmbeddingState state) => new()
        {
            Id = NormalizeTenant(state.TenantId),
            TenantId = state.TenantId,
            RunState = state.Run?.State.ToString(),
            LeaseUntil = state.Run?.LeaseUntil?.UtcDateTime,
            UpdatedAt = state.UpdatedAt.UtcDateTime,
            HasPurges = state.PendingPurges is { Count: > 0 },
            Data = JsonSerializer.Serialize(state)
        };

        public MemoryEmbeddingState ToState()
        {
            var state = JsonSerializer.Deserialize<MemoryEmbeddingState>(Data)!;
            state = state with { UpdatedAt = Utc(UpdatedAt) };
            if (state.Run is { } run && RunState is not null)
            {
                state = state with
                {
                    Run = run with
                    {
                        State = Enum.Parse<MemoryReindexState>(RunState),
                        LeaseUntil = LeaseUntil is { } lease ? Utc(lease) : null
                    }
                };
            }

            return state;
        }

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
