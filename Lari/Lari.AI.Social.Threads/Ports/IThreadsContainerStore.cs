namespace Lari.AI.Social.Threads.Ports;

/// <summary>Remembers the media container of a publish attempt, so a retry with the same key does not create a second one.</summary>
public interface IThreadsContainerStore
{
    /// <summary>Returns the live container id for the tenant and key, or <c>null</c>.</summary>
    ValueTask<string?> GetAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>Stores a container id until <paramref name="expiresAt"/>.</summary>
    ValueTask SetAsync(string tenantId, string idempotencyKey, string containerId, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>Forgets the container of the tenant and key.</summary>
    ValueTask RemoveAsync(string tenantId, string idempotencyKey, CancellationToken cancellationToken = default);
}
