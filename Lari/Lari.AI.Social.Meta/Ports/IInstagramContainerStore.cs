namespace Lari.AI.Social.Meta.Ports;

/// <summary>
/// Remembers the Instagram media container created for a publish attempt, so a retry with the same idempotency key
/// reuses it instead of creating a second container. A container lives about 24 hours at Instagram.
/// </summary>
public interface IInstagramContainerStore
{
    /// <summary>Returns the container id stored for the tenant and key, or null when none is live.</summary>
    ValueTask<string?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>Stores a container id until <paramref name="expiresAt"/>.</summary>
    ValueTask SetAsync(
        string tenantId,
        string idempotencyKey,
        string containerId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>Forgets the container stored for the tenant and key.</summary>
    ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);
}
