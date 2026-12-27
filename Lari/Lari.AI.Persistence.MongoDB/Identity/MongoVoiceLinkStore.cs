using Lari.AI.Core.Voice.Links;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>MongoDB-backed <see cref="IVoiceLinkStore"/> over <c>voice_links</c> and <c>voice_link_codes</c>. Only hashes are stored.</summary>
public sealed class MongoVoiceLinkStore : IVoiceLinkStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<VoiceLink> _links;
    private readonly IMongoCollection<CodeDocument> _codes;

    /// <summary>Binds the store to its collections of <paramref name="database"/>.</summary>
    public MongoVoiceLinkStore(IMongoDatabase database)
    {
        _links = database.GetCollection<VoiceLink>("voice_links");
        _codes = database.GetCollection<CodeDocument>("voice_link_codes");
    }

    /// <summary>Creates the unique indexes and a TTL index that removes expired codes.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _links.Indexes.CreateOneAsync(
            new CreateIndexModel<VoiceLink>(
                Builders<VoiceLink>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.PersonKey),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
        var keys = Builders<CodeDocument>.IndexKeys;
        await _codes.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<CodeDocument>(
                    keys.Ascending(value => value.TenantId).Ascending(value => value.CodeHash), new CreateIndexOptions { Unique = true }),
                new CreateIndexModel<CodeDocument>(
                    keys.Ascending(value => value.ExpiresAtUtc), new CreateIndexOptions { ExpireAfter = TimeSpan.Zero })
            ],
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> SaveCodeAsync(VoiceLinkCode code, CancellationToken cancellationToken = default)
    {
        var id = $"{code.TenantId}\n{code.UserId}";
        try
        {
            await _codes.ReplaceOneAsync(
                value => value.Id == id,
                new CodeDocument(id, code.TenantId, code.UserId, code.CodeHash, code.ExpiresAt.UtcDateTime, code.Attempts),
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async ValueTask<VoiceLinkCode?> RedeemCodeAsync(
        string tenantId, string codeHash, int maxAttempts, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // Counted before it is compared, so concurrent guesses cannot get more tries than the limit.
        await _codes.UpdateManyAsync(
            value => value.TenantId == tenantId,
            Builders<CodeDocument>.Update.Inc(value => value.Attempts, 1),
            cancellationToken: cancellationToken);
        var moment = now.UtcDateTime;
        var found = await _codes.FindOneAndDeleteAsync<CodeDocument>(
            value => value.TenantId == tenantId && value.CodeHash == codeHash
                && value.ExpiresAtUtc > moment && value.Attempts <= maxAttempts,
            cancellationToken: cancellationToken);
        await _codes.DeleteManyAsync(value => value.TenantId == tenantId && value.Attempts >= maxAttempts, cancellationToken);
        return found is null
            ? null
            : new VoiceLinkCode(
                found.TenantId, found.UserId, found.CodeHash,
                new DateTimeOffset(DateTime.SpecifyKind(found.ExpiresAtUtc, DateTimeKind.Utc)), found.Attempts);
    }

    /// <inheritdoc />
    public async ValueTask SaveLinkAsync(VoiceLink link, CancellationToken cancellationToken = default)
    {
        await _links.DeleteManyAsync(
            value => value.TenantId == link.TenantId && value.PersonKey == link.PersonKey, cancellationToken);
        await _links.InsertOneAsync(link, null, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<VoiceLink?> FindAsync(string tenantId, string personKey, CancellationToken cancellationToken = default)
        => await _links.Find(value => value.TenantId == tenantId && value.PersonKey == personKey).FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<VoiceLink>> ListAsync(
        string tenantId, string userId, CancellationToken cancellationToken = default)
        => await _links.Find(value => value.TenantId == tenantId && value.UserId == userId).ToListAsync(cancellationToken);

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
        => (await _links.DeleteOneAsync(
            value => value.Id == id && value.TenantId == tenantId && value.UserId == userId, cancellationToken)).DeletedCount > 0;

    private sealed record CodeDocument(
        string Id, string TenantId, string UserId, string CodeHash, DateTime ExpiresAtUtc, int Attempts);
}
