using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>The outcome of creating a subscription or rotating its secret: the stored subscription and the only copy of the secret, or the reason it was refused.</summary>
public sealed record WebhookSecretResult(WebhookSubscription? Subscription, string? Secret, string? Error);

/// <summary>The outcome of a change that can be refused.</summary>
public sealed record WebhookChangeResult(WebhookSubscription? Subscription, string? Error, bool NotFound = false);

/// <summary>
/// Manages the webhook subscriptions of the tenants and queues deliveries. <see cref="PublishAsync"/> is the entry point for the code that
/// produces events: it writes one pending delivery per matching subscription and returns; the <see cref="WebhookDeliveryWorker"/> sends
/// them, so a slow or dead receiver never slows the producer.
/// </summary>
public sealed class WebhookService
{
    /// <summary>The start of every signing secret.</summary>
    public const string SecretPrefix = "whsec_";

    private readonly IWebhookStore _store;
    private readonly ISecretEncryptionService _encryption;
    private readonly WebhookEndpointValidator _validator;
    private readonly ISecurityAuditStore? _audit;
    private readonly WebhookOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the service.</summary>
    public WebhookService(
        IWebhookStore store,
        ISecretEncryptionService encryption,
        WebhookEndpointValidator validator,
        ISecurityAuditStore? audit = null,
        WebhookOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _encryption = encryption;
        _validator = validator;
        _audit = audit;
        _options = options ?? new WebhookOptions();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Creates a subscription. The secret in the result is shown once and cannot be read again.</summary>
    public async ValueTask<WebhookSecretResult> CreateAsync(
        string tenantId, string userId, string? url, IReadOnlyList<string>? eventTypes, string? description, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        var problem = Validate(eventTypes, description) ?? await _validator.ValidateAsync(url, cancellationToken);
        if (problem is not null)
        {
            return new WebhookSecretResult(null, null, problem);
        }

        if ((await _store.ListSubscriptionsAsync(tenantId, cancellationToken)).Count >= _options.MaxSubscriptionsPerTenant)
        {
            return new WebhookSecretResult(null, null, $"A tenant may have at most {_options.MaxSubscriptionsPerTenant} webhooks.");
        }

        var secret = NewSecret();
        var (encrypted, iv) = _encryption.Encrypt(secret);
        var now = _time.GetUtcNow();
        var subscription = new WebhookSubscription(
            Guid.CreateVersion7(), tenantId, url!.Trim(), Clean(eventTypes!), encrypted, iv, secret[^4..], true, description?.Trim(), now, userId, now);
        await _store.UpsertSubscriptionAsync(subscription, cancellationToken);
        await AuditAsync(subscription, userId, SecurityAuditAction.WebhookCreated,
            JsonSerializer.Serialize(new { host = new Uri(subscription.Url).Host, eventTypes = subscription.EventTypes }), cancellationToken);
        return new WebhookSecretResult(subscription, secret, null);
    }

    /// <summary>Changes the address, the event types, the note or the enabled flag of a subscription; a value left <c>null</c> is kept.</summary>
    public async ValueTask<WebhookChangeResult> UpdateAsync(
        string tenantId, string userId, Guid id, string? url, IReadOnlyList<string>? eventTypes, bool? enabled, string? description, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (await _store.GetSubscriptionAsync(tenantId, id, cancellationToken) is not { } current)
        {
            return new WebhookChangeResult(null, null, true);
        }

        if (eventTypes is not null || description is not null)
        {
            if (Validate(eventTypes ?? current.EventTypes, description) is { } problem)
            {
                return new WebhookChangeResult(null, problem);
            }
        }

        var changed = new List<string>();
        var next = current;
        if (url is not null && !string.Equals(url.Trim(), current.Url, StringComparison.Ordinal))
        {
            if (await _validator.ValidateAsync(url, cancellationToken) is { } urlProblem)
            {
                return new WebhookChangeResult(null, urlProblem);
            }

            next = next with { Url = url.Trim() };
            changed.Add("url");
        }

        if (eventTypes is not null)
        {
            next = next with { EventTypes = Clean(eventTypes) };
            changed.Add("eventTypes");
        }

        if (enabled is { } flag && flag != current.Enabled)
        {
            next = next with { Enabled = flag };
            changed.Add("enabled");
        }

        if (description is not null)
        {
            next = next with { Description = description.Trim() };
            changed.Add("description");
        }

        if (changed.Count == 0)
        {
            return new WebhookChangeResult(current, null);
        }

        next = next with { UpdatedAt = _time.GetUtcNow() };
        await _store.UpsertSubscriptionAsync(next, cancellationToken);
        await AuditAsync(next, userId, SecurityAuditAction.WebhookChanged, JsonSerializer.Serialize(new { changed }), cancellationToken);
        return new WebhookChangeResult(next, null);
    }

    /// <summary>Replaces the signing secret; the new secret is shown once. Deliveries already queued are signed with the new secret.</summary>
    public async ValueTask<WebhookSecretResult?> RotateSecretAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (await _store.GetSubscriptionAsync(tenantId, id, cancellationToken) is not { } current)
        {
            return null;
        }

        var secret = NewSecret();
        var (encrypted, iv) = _encryption.Encrypt(secret);
        var next = current with { EncryptedSecret = encrypted, SecretIv = iv, SecretHint = secret[^4..], UpdatedAt = _time.GetUtcNow() };
        await _store.UpsertSubscriptionAsync(next, cancellationToken);
        await AuditAsync(next, userId, SecurityAuditAction.WebhookSecretRotated, "{}", cancellationToken);
        return new WebhookSecretResult(next, secret, null);
    }

    /// <summary>Deletes a subscription and its delivery log.</summary>
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, Guid id, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (await _store.GetSubscriptionAsync(tenantId, id, cancellationToken) is not { } current
            || !await _store.DeleteSubscriptionAsync(tenantId, id, cancellationToken))
        {
            return false;
        }

        await AuditAsync(current, userId, SecurityAuditAction.WebhookDeleted, "{}", cancellationToken);
        return true;
    }

    /// <summary>One subscription of the tenant.</summary>
    public ValueTask<WebhookSubscription?> GetAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => _store.GetSubscriptionAsync(Normalize(tenantId), id, cancellationToken);

    /// <summary>The subscriptions of the tenant.</summary>
    public ValueTask<IReadOnlyList<WebhookSubscription>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => _store.ListSubscriptionsAsync(Normalize(tenantId), cancellationToken);

    /// <summary>The delivery log of the tenant, newest first.</summary>
    public ValueTask<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(
        string tenantId, Guid? subscriptionId, WebhookDeliveryStatus? status, int limit, CancellationToken cancellationToken = default)
        => _store.ListDeliveriesAsync(Normalize(tenantId), subscriptionId, status, Math.Clamp(limit, 1, 200), cancellationToken);

    /// <summary>One delivery with its attempt log.</summary>
    public ValueTask<WebhookDelivery?> GetDeliveryAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
        => _store.GetDeliveryAsync(Normalize(tenantId), id, cancellationToken);

    /// <summary>
    /// Queues an event for every enabled subscription of the tenant that wants its type, and returns how many deliveries were queued. The body
    /// is <c>{ id, type, createdAt, tenantId, data }</c>; an event whose body is over <see cref="WebhookOptions.MaxPayloadBytes"/> is not queued.
    /// </summary>
    public async ValueTask<int> PublishAsync(string tenantId, string eventType, object? data, string? eventId = null, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (!WebhookEventTypes.IsValidName(eventType))
        {
            throw new ArgumentException("The event type must be lower-case words joined by dots, at most 100 characters.", nameof(eventType));
        }

        var subscriptions = (await _store.ListSubscriptionsAsync(tenantId, cancellationToken)).Where(s => s.Matches(eventType)).ToList();
        return subscriptions.Count == 0 ? 0 : await QueueAsync(tenantId, subscriptions, eventType, data, eventId, cancellationToken);
    }

    /// <summary>Queues a <c>webhook.test</c> event to one subscription, whatever its event types, and returns the delivery id; <c>null</c> when the subscription does not exist.</summary>
    public async ValueTask<Guid?> SendTestAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (await _store.GetSubscriptionAsync(tenantId, id, cancellationToken) is not { } subscription)
        {
            return null;
        }

        await QueueAsync(tenantId, [subscription with { Enabled = true }], WebhookEventTypes.Test, new { message = "This is a test event." }, null, cancellationToken);
        return (await _store.ListDeliveriesAsync(tenantId, id, null, 1, cancellationToken)).FirstOrDefault()?.Id;
    }

    /// <summary>
    /// Sends a delivery again by hand: a new delivery with the same event id and body is queued for the same subscription, due now. Returns
    /// <c>null</c> when the delivery does not exist. The original keeps its log.
    /// </summary>
    public async ValueTask<WebhookDelivery?> ResendAsync(string tenantId, string userId, Guid deliveryId, CancellationToken cancellationToken = default)
    {
        tenantId = Normalize(tenantId);
        if (await _store.GetDeliveryAsync(tenantId, deliveryId, cancellationToken) is not { } original
            || await _store.GetSubscriptionAsync(tenantId, original.SubscriptionId, cancellationToken) is not { } subscription)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var copy = new WebhookDelivery(
            Guid.CreateVersion7(), tenantId, original.SubscriptionId, original.EventId, original.EventType, original.Payload,
            WebhookDeliveryStatus.Pending, now, now, [], original.Id);
        await _store.AddDeliveryAsync(copy, cancellationToken);
        await AuditAsync(subscription, userId, SecurityAuditAction.WebhookResent,
            JsonSerializer.Serialize(new { delivery = copy.Id, repeats = original.Id }), cancellationToken);
        return copy;
    }

    private async ValueTask<int> QueueAsync(
        string tenantId, IReadOnlyList<WebhookSubscription> subscriptions, string eventType, object? data, string? eventId, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        eventId = string.IsNullOrWhiteSpace(eventId) ? "evt_" + Guid.CreateVersion7().ToString("N") : eventId.Trim();
        var payload = JsonSerializer.Serialize(new { id = eventId, type = eventType, createdAt = now, tenantId, data });
        if (System.Text.Encoding.UTF8.GetByteCount(payload) > _options.MaxPayloadBytes)
        {
            return 0;
        }

        foreach (var subscription in subscriptions)
        {
            await _store.AddDeliveryAsync(
                new WebhookDelivery(Guid.CreateVersion7(), tenantId, subscription.Id, eventId, eventType, payload,
                    WebhookDeliveryStatus.Pending, now, now, []),
                cancellationToken);
        }

        return subscriptions.Count;
    }

    private static string? Validate(IReadOnlyList<string>? eventTypes, string? description)
    {
        if (eventTypes is null || eventTypes.Count == 0 || eventTypes.Count > 20 || eventTypes.Any(type => !WebhookEventTypes.IsValidPattern(type?.Trim())))
        {
            return "Give 1 to 20 event types: a name such as run.completed, a prefix such as run.*, or *.";
        }

        return description is { Length: > 200 } ? "The description may have at most 200 characters." : null;
    }

    private static List<string> Clean(IReadOnlyList<string> eventTypes)
        => eventTypes.Select(type => type.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private static string NewSecret() => SecretPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Normalize(string tenantId) => (tenantId ?? string.Empty).Trim().ToLowerInvariant();

    private async ValueTask AuditAsync(WebhookSubscription subscription, string userId, SecurityAuditAction action, string detail, CancellationToken cancellationToken)
    {
        if (_audit is not null)
        {
            await _audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), subscription.TenantId, userId, subscription.Id.ToString(), action, detail, _time.GetUtcNow()),
                cancellationToken);
        }
    }
}
