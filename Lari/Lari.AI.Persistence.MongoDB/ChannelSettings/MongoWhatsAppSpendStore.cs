using Lari.AI.Core.ChannelSettings;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.ChannelSettings;

/// <summary>
/// MongoDB-backed <see cref="IWhatsAppSpendStore"/> over <c>whatsapp_spend_charges</c>, one document per message, and
/// <c>whatsapp_spend_warnings</c>, one per tenant and month. Reservations of one tenant, month and kind are serialized
/// by a short lease in <c>whatsapp_spend_locks</c>, so it works without transactions.
/// </summary>
public sealed class MongoWhatsAppSpendStore(IMongoDatabase database) : IWhatsAppSpendStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<Document> _charges = database.GetCollection<Document>("whatsapp_spend_charges");
    private readonly IMongoCollection<BsonDocument> _warnings = database.GetCollection<BsonDocument>("whatsapp_spend_warnings");

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private readonly IMongoCollection<BsonDocument> _locks = database.GetCollection<BsonDocument>("whatsapp_spend_locks");

    /// <summary>Creates the indexes of the monthly sum and of the delivery reports.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
        => await _charges.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<Document>(
                    Builders<Document>.IndexKeys.Ascending(value => value.TenantId).Ascending(value => value.Month),
                    new CreateIndexOptions { Name = "ix_whatsapp_spend_month" }),
                new CreateIndexModel<Document>(
                    Builders<Document>.IndexKeys.Ascending(value => value.ProviderMessageId),
                    new CreateIndexOptions<Document>
                    {
                        Name = "ix_whatsapp_spend_provider_message",
                        PartialFilterExpression = Builders<Document>.Filter.Type(value => value.ProviderMessageId, BsonType.String)
                    })
            ],
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask<WhatsAppSpendReservation> ReserveAsync(
        WhatsAppSpendRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var charge = request.Charge;
        var scope = Builders<BsonDocument>.Filter.Eq("_id", Scope(charge.TenantId, charge.Month, charge.Simulated));
        var owner = Guid.CreateVersion7().ToString("N");
        var mine = scope & Builders<BsonDocument>.Filter.Eq("owner", owner);

        while (true)
        {
            await AcquireAsync(scope, owner, cancellationToken);
            try
            {
                await RemoveAsync(charge.EntryId, cancellationToken);
                var reservation = request.Decide(
                    await ListAsync(charge.TenantId, charge.Month, charge.Simulated, cancellationToken));
                if (reservation.Charge is not { } reserved)
                {
                    return reservation;
                }

                // A lease that expired during a stall was taken by another reservation: decide again.
                var renewed = await _locks.UpdateOneAsync(
                    mine,
                    Builders<BsonDocument>.Update.Set("until", DateTime.UtcNow + Lease),
                    cancellationToken: cancellationToken);
                if (renewed.MatchedCount == 0)
                {
                    continue;
                }

                await SaveAsync(reserved, cancellationToken);
                return reservation;
            }
            finally
            {
                await _locks.DeleteOneAsync(mine, CancellationToken.None);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WhatsAppSpendCharge>> ListAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default)
        => (await _charges
                .Find(value => value.TenantId == tenantId && value.Month == month && value.Simulated == simulated)
                .ToListAsync(cancellationToken))
            .Select(value => value.Charge)
            .ToArray();

    /// <inheritdoc />
    public async ValueTask<WhatsAppSpendCharge?> FindByProviderMessageIdAsync(
        string providerMessageId, CancellationToken cancellationToken = default)
        => (await _charges.Find(value => value.ProviderMessageId == providerMessageId).FirstOrDefaultAsync(cancellationToken))?.Charge;

    /// <inheritdoc />
    public async ValueTask<WhatsAppSpendCharge?> GetAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var id = entryId.ToString("N");
        return (await _charges.Find(value => value.Id == id).FirstOrDefaultAsync(cancellationToken))?.Charge;
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(WhatsAppSpendCharge charge, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(charge);
        var id = charge.EntryId.ToString("N");
        await _charges.ReplaceOneAsync(
            value => value.Id == id,
            new Document
            {
                Id = id,
                TenantId = charge.TenantId,
                Month = charge.Month,
                Simulated = charge.Simulated,
                ProviderMessageId = charge.ProviderMessageId,
                Charge = charge
            },
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var id = entryId.ToString("N");
        await _charges.DeleteOneAsync(value => value.Id == id, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryMarkWarnedAsync(
        string tenantId, string month, bool simulated, CancellationToken cancellationToken = default)
    {
        try
        {
            await _warnings.InsertOneAsync(
                new BsonDocument("_id", Scope(tenantId, month, simulated)),
                cancellationToken: cancellationToken);
            return true;
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    private static BsonDocument Scope(string tenantId, string month, bool simulated)
        => new() { { "tenant", tenantId }, { "month", month }, { "simulated", simulated } };

    private async Task AcquireAsync(
        FilterDefinition<BsonDocument> scope, string owner, CancellationToken cancellationToken)
    {
        while (true)
        {
            var now = DateTime.UtcNow;
            try
            {
                // Matches a free (expired) lease or inserts one; a held lease makes the insert a duplicate key.
                await _locks.UpdateOneAsync(
                    scope & Builders<BsonDocument>.Filter.Lt("until", now),
                    Builders<BsonDocument>.Update.Set("owner", owner).Set("until", now + Lease),
                    new UpdateOptions { IsUpsert = true },
                    cancellationToken);
                return;
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                await Task.Delay(Random.Shared.Next(5, 25), cancellationToken);
            }
        }
    }

    private sealed class Document
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;

        public string TenantId { get; set; } = string.Empty;

        public string Month { get; set; } = string.Empty;

        public bool Simulated { get; set; }

        public string? ProviderMessageId { get; set; }

        public WhatsAppSpendCharge Charge { get; set; } = null!;
    }
}
