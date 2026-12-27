using Lari.AI.Core.ChannelSettings;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelSettings;

/// <summary>MongoDB-backed <see cref="IWhatsAppRulesStore"/> over <c>whatsapp_rules</c>, one document per tenant.</summary>
public sealed class MongoWhatsAppRulesStore(IMongoDatabase database) : IWhatsAppRulesStore
{
    private readonly IMongoCollection<Document> _rules = database.GetCollection<Document>("whatsapp_rules");

    /// <inheritdoc />
    public async ValueTask<WhatsAppRules?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => (await _rules.Find(value => value.TenantId == tenantId).FirstOrDefaultAsync(cancellationToken))?.Rules;

    /// <inheritdoc />
    public async ValueTask SaveAsync(WhatsAppRules rules, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        await _rules.ReplaceOneAsync(
            value => value.TenantId == rules.TenantId,
            new Document { TenantId = rules.TenantId, Rules = rules },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    private sealed class Document
    {
        [BsonId]
        public string TenantId { get; set; } = string.Empty;

        public WhatsAppRules Rules { get; set; } = null!;
    }
}
