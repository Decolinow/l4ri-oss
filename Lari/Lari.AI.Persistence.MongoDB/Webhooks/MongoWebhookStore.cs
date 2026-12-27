using Lari.AI.Core.Webhooks;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Webhooks;

/// <summary>
/// MongoDB-backed <see cref="IWebhookStore"/> over the <c>webhook_subscriptions</c> and <c>webhook_deliveries</c> collections. Every read
/// filters by tenant. <see cref="ClaimDueAsync"/> leases each delivery with one atomic <c>FindOneAndUpdate</c>, so replicas never send the
/// same delivery at the same time.
/// </summary>
public sealed class MongoWebhookStore : IWebhookStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<WebhookSubscription> _subscriptions;
    private readonly IMongoCollection<WebhookDelivery> _deliveries;

    /// <summary>Binds the store to the two collections of <paramref name="database"/>; no I/O happens until a method is called.</summary>
    public MongoWebhookStore(IMongoDatabase database)
    {
        _subscriptions = database.GetCollection<WebhookSubscription>("webhook_subscriptions");
        _deliveries = database.GetCollection<WebhookDelivery>("webhook_deliveries");
    }

    /// <summary>Creates the tenant index of the subscriptions and the due and listing indexes of the deliveries.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _subscriptions.Indexes.CreateOneAsync(
            new CreateIndexModel<WebhookSubscription>(
                Builders<WebhookSubscription>.IndexKeys.Ascending(value => value.TenantId),
                new CreateIndexOptions { Name = "tenant" }),
            cancellationToken: cancellationToken);
        await _deliveries.Indexes.CreateOneAsync(
            new CreateIndexModel<WebhookDelivery>(
                Builders<WebhookDelivery>.IndexKeys.Ascending(value => value.Status).Ascending(value => value.NextAttemptAt),
                new CreateIndexOptions { Name = "status_due" }),
            cancellationToken: cancellationToken);
        await _deliveries.Indexes.CreateOneAsync(
            new CreateIndexModel<WebhookDelivery>(
                Builders<WebhookDelivery>.IndexKeys.Ascending(value => value.TenantId).Descending(value => value.CreatedAt),
                new CreateIndexOptions { Name = "tenant_created" }),
            cancellationToken: cancellationToken);
        await _deliveries.Indexes.CreateOneAsync(
            new CreateIndexModel<WebhookDelivery>(
                Builders<WebhookDelivery>.IndexKeys.Ascending(value => value.SubscriptionId),
                new CreateIndexOptions { Name = "subscription" }),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask UpsertSubscriptionAsync(WebhookSubscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        var value = subscription with { TenantId = Normalize(subscription.TenantId) };
        await _subscriptions.ReplaceOneAsync(item => item.Id == value.Id, value, new ReplaceOptions { IsUpsert = true }, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookSubscription?> GetSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        return await _subscriptions.Find(item => item.Id == id && item.TenantId == tenant).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        return await _subscriptions.Find(item => item.TenantId == tenant).SortBy(item => item.CreatedAt).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        var result = await _subscriptions.DeleteOneAsync(item => item.Id == id && item.TenantId == tenant, cancellationToken);
        if (result.DeletedCount == 0)
        {
            return false;
        }

        await _deliveries.DeleteManyAsync(item => item.SubscriptionId == id && item.TenantId == tenant, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask AddDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        await _deliveries.InsertOneAsync(delivery with { TenantId = Normalize(delivery.TenantId) }, null, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        // No upsert: a delivery deleted with its subscription while an attempt was running is not brought back.
        await _deliveries.ReplaceOneAsync(item => item.Id == delivery.Id, delivery with { TenantId = Normalize(delivery.TenantId) }, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<WebhookDelivery?> GetDeliveryAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        var tenant = Normalize(tenantId);
        return await _deliveries.Find(item => item.Id == id && item.TenantId == tenant).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(
        string tenantId, Guid? subscriptionId, WebhookDeliveryStatus? status, int limit, CancellationToken cancellationToken = default)
    {
        var filters = Builders<WebhookDelivery>.Filter;
        var filter = filters.Eq(item => item.TenantId, Normalize(tenantId));
        if (subscriptionId is { } subscription)
        {
            filter &= filters.Eq(item => item.SubscriptionId, subscription);
        }

        if (status is { } wanted)
        {
            filter &= filters.Eq(item => item.Status, wanted);
        }

        return await _deliveries.Find(filter).SortByDescending(item => item.CreatedAt).Limit(Math.Max(1, limit)).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int batchSize, CancellationToken cancellationToken = default)
    {
        var filters = Builders<WebhookDelivery>.Filter;
        var due = filters.Eq(item => item.Status, WebhookDeliveryStatus.Pending)
            & filters.Lte(item => item.NextAttemptAt, now)
            & (filters.Eq(item => item.LeasedUntil, null) | filters.Lte(item => item.LeasedUntil, now));
        var claimed = new List<WebhookDelivery>();
        for (var index = 0; index < Math.Max(1, batchSize); index++)
        {
            var delivery = await _deliveries.FindOneAndUpdateAsync(
                due,
                Builders<WebhookDelivery>.Update.Set(item => item.LeasedUntil, leaseUntil),
                new FindOneAndUpdateOptions<WebhookDelivery>
                {
                    Sort = Builders<WebhookDelivery>.Sort.Ascending(item => item.NextAttemptAt),
                    ReturnDocument = ReturnDocument.After
                },
                cancellationToken);
            if (delivery is null)
            {
                break;
            }

            claimed.Add(delivery);
        }

        return claimed;
    }

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();
}
