using System.Collections.Concurrent;
using Lari.AI.Core.Webhooks;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>A webhook store that keeps subscriptions and the delivery log in memory, for a single process.</summary>
public sealed class InMemoryWebhookStore : IWebhookStore
{
    private readonly ConcurrentDictionary<Guid, WebhookSubscription> _subscriptions = new();
    private readonly ConcurrentDictionary<Guid, WebhookDelivery> _deliveries = new();
    private readonly object _claimGate = new();

    /// <inheritdoc />
    public ValueTask UpsertSubscriptionAsync(WebhookSubscription subscription, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        _subscriptions[subscription.Id] = subscription;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<WebhookSubscription?> GetSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_subscriptions.TryGetValue(id, out var value) && Same(value.TenantId, tenantId) ? value : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookSubscription>> ListSubscriptionsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<WebhookSubscription>>(
            _subscriptions.Values.Where(s => Same(s.TenantId, tenantId)).OrderBy(s => s.CreatedAt).ToList());

    /// <inheritdoc />
    public ValueTask<bool> DeleteSubscriptionAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        if (!_subscriptions.TryGetValue(id, out var value) || !Same(value.TenantId, tenantId) || !_subscriptions.TryRemove(id, out _))
        {
            return ValueTask.FromResult(false);
        }

        foreach (var delivery in _deliveries.Values.Where(d => d.SubscriptionId == id).ToList())
        {
            _deliveries.TryRemove(delivery.Id, out _);
        }

        return ValueTask.FromResult(true);
    }

    /// <inheritdoc />
    public ValueTask AddDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        _deliveries[delivery.Id] = delivery;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        // A delivery deleted with its subscription while an attempt was running is not brought back.
        if (_deliveries.ContainsKey(delivery.Id))
        {
            _deliveries[delivery.Id] = delivery;
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<WebhookDelivery?> GetDeliveryAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_deliveries.TryGetValue(id, out var value) && Same(value.TenantId, tenantId) ? value : null);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(
        string tenantId, Guid? subscriptionId, WebhookDeliveryStatus? status, int limit, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<WebhookDelivery>>(
            _deliveries.Values
                .Where(d => Same(d.TenantId, tenantId)
                    && (subscriptionId is null || d.SubscriptionId == subscriptionId)
                    && (status is null || d.Status == status))
                .OrderByDescending(d => d.CreatedAt)
                .Take(Math.Max(1, limit))
                .ToList());

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(
        DateTimeOffset now, DateTimeOffset leaseUntil, int batchSize, CancellationToken cancellationToken = default)
    {
        lock (_claimGate)
        {
            var due = _deliveries.Values
                .Where(d => d.Status == WebhookDeliveryStatus.Pending && d.NextAttemptAt <= now && (d.LeasedUntil is null || d.LeasedUntil <= now))
                .OrderBy(d => d.NextAttemptAt)
                .Take(Math.Max(1, batchSize))
                .Select(d => d with { LeasedUntil = leaseUntil })
                .ToList();
            foreach (var delivery in due)
            {
                _deliveries[delivery.Id] = delivery;
            }

            return ValueTask.FromResult<IReadOnlyList<WebhookDelivery>>(due);
        }
    }

    private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
}
