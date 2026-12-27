namespace Lari.AI.Core.Webhooks;

/// <summary>Stores the webhook subscriptions of the tenants and the log of their deliveries.</summary>
public interface IWebhookStore
{
    /// <summary>Adds or replaces a subscription.</summary>
    ValueTask UpsertSubscriptionAsync(WebhookSubscription subscription, CancellationToken cancellationToken = default);

    /// <summary>One subscription of the tenant; <c>null</c> when it does not exist there.</summary>
    ValueTask<WebhookSubscription?> GetSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>The subscriptions of the tenant, oldest first.</summary>
    ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Deletes a subscription and its deliveries; <c>false</c> when it does not exist in the tenant.</summary>
    ValueTask<bool> DeleteSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>Adds a delivery.</summary>
    ValueTask AddDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default);

    /// <summary>Replaces a delivery (after an attempt).</summary>
    ValueTask UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default);

    /// <summary>One delivery of the tenant; <c>null</c> when it does not exist there.</summary>
    ValueTask<WebhookDelivery?> GetDeliveryAsync(string tenantId, Guid id, CancellationToken cancellationToken = default);

    /// <summary>The deliveries of the tenant, newest first, optionally of one subscription or one status.</summary>
    ValueTask<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(
        string tenantId, Guid? subscriptionId, WebhookDeliveryStatus? status, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes up to <paramref name="batchSize"/> pending deliveries that are due at <paramref name="now"/> and not leased by another worker,
    /// marks them leased until <paramref name="leaseUntil"/> and returns them. The take is atomic: two workers never get the same delivery.
    /// </summary>
    ValueTask<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int batchSize, CancellationToken cancellationToken = default);
}
