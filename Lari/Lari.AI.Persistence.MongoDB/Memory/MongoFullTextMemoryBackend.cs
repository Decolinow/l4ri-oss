using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Memory;

/// <summary>
/// Core memory tier: MongoDB `$text` search over a dedicated `memories`
/// collection. Always active (<see cref="RequiredCategory"/> is
/// <see langword="null"/>) — memory works with no optional module enabled. Matches are ranked by the MongoDB text score, mapped to 0..1 as raw/(raw+1).
/// </summary>
public sealed class MongoFullTextMemoryBackend : IMemoryBackend, IMongoCollectionMigration, IDurableMemoryComponent
{
    private readonly IMongoCollection<UserMemory> _memories;

    /// <inheritdoc/>
    /// <remarks>Always <c>fulltext</c>.</remarks>
    public string BackendName => "fulltext";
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
        _memories = database.GetCollection<UserMemory>("memories");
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
    /// <remarks>Replaces the memory matching id, tenant and user, inserting it when absent. An id that already exists under another owner is rejected by the duplicate key and surfaced as <see cref="UnauthorizedAccessException"/>.</remarks>
    public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        // Matching the owner in the replace filter makes the ownership check atomic: a document with the same id and
        // another owner does not match, so the upsert tries to insert a second document with that _id and the unique
        // index rejects it.
        try
        {
            await _memories.ReplaceOneAsync(
                existing => existing.Id == memory.Id && existing.TenantId == memory.TenantId && existing.UserId == memory.UserId,
                memory,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            throw new UnauthorizedAccessException("The memory belongs to another owner and cannot be overwritten.", exception);
        }
    }

    /// <inheritdoc/>
    /// <remarks>MongoDB <c>$text</c> search restricted to the tenant, user and (when not blank) session; ordered by text score, then newest, then id. <paramref name="limit"/> is clamped to 1 through <see cref="MemoryRetrievalLimits.MaxTopKPerBackend"/>, and the score is the raw text score mapped to [0, 1) as raw/(raw+1).</remarks>
    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        var filterBuilder = Builders<UserMemory>.Filter;
        var filter = filterBuilder.Eq(memory => memory.TenantId, tenantId)
            & filterBuilder.Eq(memory => memory.UserId, userId)
            & filterBuilder.Text(query, new TextSearchOptions { Language = MongoMemoryTextIndex.Language(_language) });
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
                null))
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
    public async Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => await _memories
            .Find(memory => memory.Id == memoryId && memory.TenantId == tenantId && memory.UserId == userId)
            .FirstOrDefaultAsync(cancellationToken);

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
