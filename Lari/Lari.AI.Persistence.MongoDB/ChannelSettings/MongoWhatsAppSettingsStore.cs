using Lari.AI.Core.ChannelSettings;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelSettings;

/// <summary>MongoDB-backed <see cref="IWhatsAppSettingsStore"/> over <c>whatsapp_settings</c>, one document per tenant.</summary>
public sealed class MongoWhatsAppSettingsStore(IMongoDatabase database) : IWhatsAppSettingsStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<Document> _settings = database.GetCollection<Document>("whatsapp_settings");

    /// <summary>Creates the index that gives each phone number id to at most one tenant.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _settings.Indexes.CreateOneAsync(
            new CreateIndexModel<Document>(
                Builders<Document>.IndexKeys.Ascending(value => value.PhoneNumberId),
                new CreateIndexOptions<Document>
                {
                    Name = "ux_whatsapp_phone_number",
                    Unique = true,
                    PartialFilterExpression = Builders<Document>.Filter.Type(value => value.PhoneNumberId, BsonType.String)
                }),
            cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async ValueTask<WhatsAppTenantSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => (await _settings.Find(value => value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken))?.Settings;

    /// <inheritdoc />
    public async ValueTask<WhatsAppTenantSettings?> FindByPhoneNumberIdAsync(string phoneNumberId, CancellationToken cancellationToken = default)
        => (await _settings.Find(value => value.PhoneNumberId == phoneNumberId).FirstOrDefaultAsync(cancellationToken))?.Settings;

    /// <inheritdoc />
    public async ValueTask<bool> TrySaveAsync(WhatsAppTenantSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            await _settings.ReplaceOneAsync(
                value => value.TenantId == settings.TenantId,
                new Document { TenantId = settings.TenantId, PhoneNumberId = settings.PhoneNumberId, Settings = settings },
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private sealed class Document
    {
        [BsonId]
        public string TenantId { get; set; } = string.Empty;

        public string? PhoneNumberId { get; set; }

        public WhatsAppTenantSettings Settings { get; set; } = null!;
    }
}
