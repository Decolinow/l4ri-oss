using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using System.Text.RegularExpressions;

namespace Lari.AI.Persistence.MongoDB.Memory;

/// <summary>
/// Core memory tier: MongoDB `$text` search over a dedicated `memories`
/// collection. Always active (<see cref="RequiredCategory"/> is
/// <see langword="null"/>) — memory works with no optional module enabled. Matches are ranked by the MongoDB text score, mapped to 0..1 as raw/(raw+1).
/// </summary>
public sealed partial class MongoFullTextMemoryBackend : IMemoryBackend, IExpirableMemoryBackend, IMongoCollectionMigration, IDurableMemoryComponent
{
    private const string CollectionName = "memories";
    private const string ContentKeyField = "ContentKey";
    private const string ContentKeyIndex = "ux_memories_owner_content";

    private readonly IMongoCollection<UserMemory> _memories;

    /// <inheritdoc/>
    /// <remarks>Always <c>fulltext</c>.</remarks>
    public string BackendName => "fulltext";
    /// <inheritdoc/>
    public bool SupportsAgentScope => true;
    /// <inheritdoc/>
    public string DurableComponentName => "MongoDB full-text memory";
    /// <inheritdoc/>
    /// <remarks>Always <see langword="null"/>: this tier is core and needs no optional module.</remarks>
    public ModuleCategory? RequiredCategory => null;

    private readonly MemoryFullTextLanguage _language;

    /// <summary>Binds the tier to the <c>memories</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    /// <param name="options">The language of the tier (<c>Memory:FullText:Language</c>); null is <c>simple</c> (no stemming or stop words).</param>
    public MongoFullTextMemoryBackend(IMongoDatabase database, MemoryFullTextOptions? options = null)
    {
        _memories = database.GetCollection<UserMemory>(CollectionName);
        _language = options?.ParsedLanguage ?? MemoryFullTextLanguage.Simple;
    }

    /// <inheritdoc/>
    /// <remarks>(Re)builds the compound index on (tenant, user, text of <c>Content</c>) with the configured default language, dropping a text index that was built with another language first. When another replica is building or has rebuilt the index at the same time, it retries up to five attempts with a growing delay before the error propagates. Existing memories are not touched.</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        // Two replicas that start together both rebuild the index: the one that loses the race meets an index that exists with other
        // options, or one that is being built. It waits a moment and looks again, so the start of the host never fails on the other replica's work.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await RebuildTextIndexAsync(cancellationToken);
                return;
            }
            catch (MongoCommandException exception) when (attempt < 5 && MongoMemoryTextIndex.IsConcurrentIndexConflict(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }
    }

    private async Task RebuildTextIndexAsync(CancellationToken cancellationToken)
    {
        // A text index keeps the default_language it was built with and cannot change it in place: when the setting changed, the index is
        // dropped here and built again below. The memories are not touched.
        await DropTextIndexWhenLanguageChangedAsync(cancellationToken);

        // a $text query and a (TenantId, UserId)
        // equality filter used to live in two separate indexes — Mongo can only
        // use one index per query, so combining them meant either the text index
        // or the tenant/user index (but not both) actually backed the query,
        // with the other filter applied as an in-memory post-filter over
        // whatever candidates the chosen index returned. A single compound
        // index with the equality fields *before* the text key lets Mongo use
        // (TenantId, UserId) as an index prefix together with the text search in
        // one index, keeping tenant isolation index-covered even in large
        // collections.
        await _memories.Indexes.CreateOneAsync(
            new CreateIndexModel<UserMemory>(
                Builders<UserMemory>.IndexKeys
                    .Ascending(memory => memory.TenantId)
                    .Ascending(memory => memory.UserId)
                    .Text(memory => memory.Content),
                new CreateIndexOptions { DefaultLanguage = MongoMemoryTextIndex.Language(_language) }),
            cancellationToken: cancellationToken);

        // The text index cannot serve a query without $text, such as the lookup of a memory by its content.
        await _memories.Indexes.CreateOneAsync(
            new CreateIndexModel<UserMemory>(
                Builders<UserMemory>.IndexKeys
                    .Ascending(memory => memory.TenantId)
                    .Ascending(memory => memory.UserId)),
            cancellationToken: cancellationToken);

        // One memory per content of a user, also between replicas. Partial, so that memories written before this key existed (some
        // of which may repeat a content) do not stop the index from being built.
        await _memories.Database.GetCollection<BsonDocument>(CollectionName).Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending(nameof(UserMemory.TenantId))
                    .Ascending(nameof(UserMemory.UserId))
                    .Ascending(ContentKeyField),
                new CreateIndexOptions<BsonDocument>
                {
                    Name = ContentKeyIndex,
                    Unique = true,
                    PartialFilterExpression = Builders<BsonDocument>.Filter.Exists(ContentKeyField)
                }),
            cancellationToken: cancellationToken);
    }

    private async Task DropTextIndexWhenLanguageChangedAsync(CancellationToken cancellationToken)
    {
        List<BsonDocument> indexes;
        try
        {
            using var cursor = await _memories.Indexes.ListAsync(cancellationToken);
            indexes = await cursor.ToListAsync(cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.Code == 26 || exception.CodeName == "NamespaceNotFound")
        {
            return; // No collection yet: nothing to rebuild.
        }

        var existing = MongoMemoryTextIndex.FindTextIndex(indexes);
        if (!MongoMemoryTextIndex.NeedsRebuild(existing, _language))
        {
            return;
        }

        try
        {
            await _memories.Indexes.DropOneAsync(existing!["name"].AsString, cancellationToken);
        }
        catch (MongoCommandException exception) when (exception.CodeName == "IndexNotFound" || exception.Code == 27)
        {
            // Another replica dropped it first.
        }
    }

    /// <inheritdoc/>
    /// <remarks>Replaces the memory matching id, tenant and user, inserting it when absent. An id that already exists under another owner is rejected by the duplicate key and surfaced as <see cref="UnauthorizedAccessException"/>. A new memory whose content the user already has is refused; an existing one edited to such a content is stored.</remarks>
    /// <exception cref="DuplicateMemoryException">The user already has another memory with this content.</exception>
    public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        // Matching the owner in the replace filter makes the ownership check atomic: a document with the same id and
        // another owner does not match, so the upsert tries to insert a second document with that _id and the unique
        // index rejects it.
        var document = memory.ToBsonDocument();
        document[ContentKeyField] = MemoryContentKey.Compute(memory.Content, memory.AgentScope);
        if (memory.AgentScope is null)
        {
            // A shared memory is stored as before: no field, which the scope filter matches as null.
            document.Remove(nameof(UserMemory.AgentScope));
        }
        try
        {
            await ReplaceAsync(memory, document, cancellationToken);
        }
        catch (MongoWriteException exception) when (IsContentKeyConflict(exception))
        {
            if (await ExistsAsync(memory.TenantId, memory.UserId, memory.Id, cancellationToken) != true)
            {
                throw new DuplicateMemoryException(exception);
            }

            // An edit that makes two memories equal is the user's choice: it is stored outside the unique index.
            document.Remove(ContentKeyField);
            await ReplaceAsync(memory, document, cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new UnauthorizedAccessException("The memory belongs to another owner and cannot be overwritten.", exception);
        }
    }

    private Task ReplaceAsync(UserMemory memory, BsonDocument document, CancellationToken cancellationToken)
    {
        var filter = Builders<BsonDocument>.Filter;
        return _memories.Database.GetCollection<BsonDocument>(CollectionName).ReplaceOneAsync(
            filter.Eq("_id", memory.Id)
                & filter.Eq(nameof(UserMemory.TenantId), memory.TenantId)
                & filter.Eq(nameof(UserMemory.UserId), memory.UserId),
            document,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    private static bool IsContentKeyConflict(MongoWriteException exception)
        => exception.WriteError?.Category == ServerErrorCategory.DuplicateKey
            && exception.WriteError.Message.Contains(ContentKeyIndex, StringComparison.Ordinal);

    /// <inheritdoc/>
    /// <remarks>MongoDB <c>$text</c> search restricted to the tenant, user and (when not blank) session; ordered by text score, then newest, then id. <paramref name="limit"/> is clamped to 1 through <see cref="MemoryRetrievalLimits.MaxTopKPerBackend"/>, and the score is the raw text score mapped to [0, 1) as raw/(raw+1).</remarks>
    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
        => SearchVisibleAsync(tenantId, userId, query, sessionId, limit, agentScope: null, cancellationToken);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemorySearchResult>> SearchVisibleAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        // Only the words are searched: a quote or a leading minus in what the user typed would otherwise change the meaning of the query.
        var words = string.Join(' ', Word().Matches(query).Select(match => match.Value));
        if (words.Length == 0)
        {
            return [];
        }

        var filterBuilder = Builders<UserMemory>.Filter;
        var filter = filterBuilder.Eq(memory => memory.TenantId, tenantId)
            & filterBuilder.Eq(memory => memory.UserId, userId)
            & VisibleTo(agentScope)
            & filterBuilder.Text(words, new TextSearchOptions { Language = MongoMemoryTextIndex.Language(_language) });
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            filter &= filterBuilder.Eq(memory => memory.SessionId, sessionId);
        }

        // Sorted server-side by MongoDB's own text-relevance score, which is projected next to the document and
        // normalised to [0, 1) (raw / (raw + 1)) so it is comparable with the scores of the other memory tiers.
        var matches = await _memories.Find(filter)
            .Project<BsonDocument>(Builders<UserMemory>.Projection.MetaTextScore("textScore"))
            .Sort(Builders<UserMemory>.Sort.Combine(
                Builders<UserMemory>.Sort.MetaTextScore("textScore"),
                Builders<UserMemory>.Sort.Descending(memory => memory.CreatedAt),
                Builders<UserMemory>.Sort.Ascending(memory => memory.Id)))
            .Limit(Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend))
            .ToListAsync(cancellationToken);

        return matches
            .Select(document =>
            {
                var raw = document["textScore"].ToDouble();
                document.Remove("textScore");
                return (Memory: BsonSerializer.Deserialize<UserMemory>(document), Score: raw / (raw + 1));
            })
            .Select(entry => new MemorySearchResult(
                entry.Memory.Id,
                entry.Memory.Content,
                entry.Score,
                entry.Memory.SessionId,
                entry.Memory.Category,
                entry.Memory.Importance,
                entry.Memory.Reason,
                entry.Memory.CreatedAt,
                null)
            {
                AgentScope = entry.Memory.AgentScope
            })
            .ToArray();
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var result = await _memories.DeleteOneAsync(
            memory => memory.Id == memoryId && memory.TenantId == tenantId && memory.UserId == userId,
            cancellationToken);
        return result.DeletedCount > 0;
    }

    /// <inheritdoc/>
    public async Task<int> DeleteAllForUserAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var result = await _memories.DeleteManyAsync(
            memory => memory.TenantId == tenantId && memory.UserId == userId,
            cancellationToken);
        return (int)result.DeletedCount;
    }

    /// <inheritdoc/>
    public async Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => await _memories
            .Find(memory => memory.Id == memoryId && memory.TenantId == tenantId && memory.UserId == userId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>A case-insensitive regular expression over the content of the user's own memories, served by the (tenant, user) index.</remarks>
    public Task<UserMemory?> FindByContentAsync(
        string tenantId,
        string userId,
        string content,
        CancellationToken cancellationToken = default)
        => FindVisibleByContentAsync(tenantId, userId, content, agentScope: null, cancellationToken);

    /// <inheritdoc/>
    public async Task<UserMemory?> FindVisibleByContentAsync(
        string tenantId,
        string userId,
        string content,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        var words = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var pattern = "^\\s*" + string.Join("\\s+", words.Select(Regex.Escape)) + "\\s*$";
        var filter = Builders<UserMemory>.Filter.Eq(memory => memory.TenantId, tenantId)
            & Builders<UserMemory>.Filter.Eq(memory => memory.UserId, userId)
            & VisibleTo(agentScope)
            & Builders<UserMemory>.Filter.Regex(memory => memory.Content, new BsonRegularExpression(pattern, "i"));
        return await _memories.Find(filter)
            .SortByDescending(memory => memory.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Memories of the tenant created before <paramref name="olderThan"/>, oldest first (then by id); a limit of 0 or less lists nothing.</remarks>
    public async Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(
        string tenantId, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        var filter = Builders<UserMemory>.Filter.Eq(memory => memory.TenantId, tenantId)
            & Builders<UserMemory>.Filter.Lt(memory => memory.CreatedAt, olderThan);
        var expired = await _memories.Find(filter)
            .Sort(Builders<UserMemory>.Sort.Ascending(memory => memory.CreatedAt).Ascending(memory => memory.Id))
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return expired.Select(memory => new ExpiredMemoryRef(memory.TenantId, memory.UserId, memory.Id)).ToArray();
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    // A missing field equals null, so memories written before the scope existed stay shared.
    private static FilterDefinition<UserMemory> VisibleTo(string? agentScope)
        => Builders<UserMemory>.Filter.In(memory => memory.AgentScope, new[] { null, agentScope });

    /// <inheritdoc/>
    /// <remarks>Always returns a definite <see langword="true"/> or <see langword="false"/> (never <see langword="null"/>): a limited count of one for the owner's memory.</remarks>
    public async Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var count = await _memories.CountDocumentsAsync(
            memory => memory.Id == memoryId && memory.TenantId == tenantId && memory.UserId == userId,
            new CountOptions { Limit = 1 },
            cancellationToken);
        return count > 0;
    }
}
