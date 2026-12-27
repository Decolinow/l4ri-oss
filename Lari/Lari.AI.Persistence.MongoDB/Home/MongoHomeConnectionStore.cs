using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Secrets.Domain;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Home;

/// <summary>
/// MongoDB-backed <see cref="IHomeConnectionStore"/> over <c>home_connections</c>, one document per tenant. The token is
/// written only in the encrypted form the caller provides.
/// </summary>
public sealed class MongoHomeConnectionStore(IMongoDatabase database) : IHomeConnectionStore
{
    private readonly IMongoCollection<Document> _connections = database.GetCollection<Document>("home_connections");

    /// <inheritdoc />
    public async ValueTask<HomeConnection?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => (await _connections.Find(value => value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken))?.ToDomain();

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<HomeConnection>> ListAllAsync(CancellationToken cancellationToken = default)
        => [.. (await _connections.Find(Builders<Document>.Filter.Empty).SortBy(value => value.TenantId).ToListAsync(cancellationToken))
            .Select(value => value.ToDomain())];

    /// <inheritdoc />
    public async ValueTask UpsertAsync(HomeConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await _connections.ReplaceOneAsync(
            value => value.TenantId == connection.TenantId,
            new Document
            {
                TenantId = connection.TenantId,
                BaseUrl = connection.BaseUrl.OriginalString,
                TokenCipherText = connection.Token.CipherText,
                TokenIv = connection.Token.Iv,
                TokenHint = connection.TokenHint,
                TokenSavedAt = connection.TokenSavedAt.UtcDateTime,
                Status = connection.Status.ToString(),
                LastSeenAt = connection.LastSeenAt?.UtcDateTime
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask SetHealthAsync(string tenantId, HomeHealth health, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(health);
        var update = Builders<Document>.Update.Set(value => value.Status, health.Status.ToString());
        if (health.LastSeenAt is { } seen) update = update.Set(value => value.LastSeenAt, seen.UtcDateTime);
        await _connections.UpdateOneAsync(value => value.TenantId == tenantId, update, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, CancellationToken cancellationToken = default)
        => (await _connections.DeleteOneAsync(value => value.TenantId == tenantId, cancellationToken)).DeletedCount > 0;

    private sealed class Document
    {
        [BsonId]
        public string TenantId { get; set; } = string.Empty;

        public string BaseUrl { get; set; } = string.Empty;

        public string TokenCipherText { get; set; } = string.Empty;

        public string TokenIv { get; set; } = string.Empty;

        public string TokenHint { get; set; } = string.Empty;

        public DateTime TokenSavedAt { get; set; }

        public string Status { get; set; } = string.Empty;

        public DateTime? LastSeenAt { get; set; }

        public HomeConnection ToDomain()
            => new(TenantId, new Uri(BaseUrl), new EncryptedValue(TokenCipherText, TokenIv), TokenHint, Utc(TokenSavedAt))
            {
                Status = Enum.Parse<HomeConnectionStatus>(Status),
                LastSeenAt = LastSeenAt is { } seen ? Utc(seen) : null
            };

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
