using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// The one component that decides what a user may do in a tenant: the account and the membership must exist and be active, the
/// membership's profile ids are resolved against the built-in and the tenant's custom profiles, and the result is the union of their
/// permissions plus the membership's host-level grants. Everything that authorizes (the bearer handler, tool authorization, the agent
/// access policy, the hub) reads it, so the HTTP path and the tool path can never diverge.
/// <para>
/// Extension point for a cache: a caching decorator registered around the store-backed resolver (and store decorators that call
/// <see cref="IAccessInvalidator"/> on every write) can be added without changing this contract or any caller.
/// </para>
/// </summary>
public interface IEffectiveAccessResolver
{
    /// <summary>The effective access, or null when the user has none (unknown, inactive account or inactive or missing membership).</summary>
    ValueTask<EffectiveAccess?> ResolveAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);
}
